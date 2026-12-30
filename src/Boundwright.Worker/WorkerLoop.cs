using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Runtime;
using Boundwright.ControlPlaneClients;
using Boundwright.Worker.ControlPlane;
using Boundwright.Worker.ControlSurface;
using Boundwright.Worker.Workspace;
using Boundwright.Worker.Workspace.Cluster;

namespace Boundwright.Worker;

/// <summary>
/// The Worker Controller's behaviour: hold at most one lease, renew it while holding it, provision the
/// attempt's namespace and agent Job from a fixed template when `Worker:Workspace` is enabled, pull the commands for the
/// run it leases, hand each to the dispatcher, and give the lease up on shutdown. Reporting the run started is the
/// Supervisor's, not this loop's; the command status it reports is the adapter's answer — <c>Applied</c> only when the
/// adapter confirmed, <c>Failed</c> with the adapter's code when it refused, <c>Acknowledged</c> when no adapter is
/// configured — never a constant. SPEC §11.3, §12.3, §16.4, §16.7, §16.8, §19 LC-09, ADR-0028.
/// </summary>
/// <remarks>
/// One lease at a time is the smallest honest shape: claiming several runs this component cannot
/// execute would only hold them away from a worker that could. Everything the loop decides is
/// driven by the Control Plane's answers — it never infers that it still holds a run from a local
/// timer.
/// <para>
/// The Worker registers before its first claim, because the Control Plane refuses a lease to a worker
/// it cannot vouch for (ADR-0025). A registration that cannot be confirmed stops the Worker instead of
/// letting it idle as if healthy. On shutdown it marks itself <c>Draining</c>, releases any lease, and
/// deregisters, in that order. SPEC §19, ADR-0025.
/// </para>
/// <para>
/// The cursor is the highest sequence this worker has acknowledged for the run. It is advanced only after
/// the acknowledgement succeeds, so a crash between receiving and acknowledging re-offers the command
/// rather than skipping it — at-least-once, as SPEC §16.4 asks and never exactly-once.
/// </para>
/// </remarks>
public sealed class WorkerLoop(
    ILeaseClient leases,
    ICommandClient commands,
    IWorkerClient workers,
    WorkerControlPlaneOptions options,
    TimeProvider timeProvider,
    ILogger<WorkerLoop> logger,
    WorkspaceReconciler? workspaces = null,
    IAgentCommandDispatcher? dispatcher = null,
    IAssignedRunLease? assignedRun = null,
    IRunFinishClient? finishes = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Worker Controller started as {WorkerId}.", options.WorkerId);
        }

        await CheckWorkspaceAuthorityAsync(stoppingToken);
        await RegisterAtStartupAsync(stoppingToken);

        // Due at once, so the loop checks the registration before its first claim rather than trusting
        // the startup answer for a whole interval. ADR-0025.
        var state = new WorkerLoopState(timeProvider.GetUtcNow());

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var registrationDecision = await ServiceRegistrationAsync(state, stoppingToken);
                if (registrationDecision is LoopDecision.Stop)
                {
                    break;
                }

                if (registrationDecision is LoopDecision.Skip)
                {
                    continue;
                }

                await RunCleanupIfDueAsync(state, stoppingToken);

                var decision = state.Held is null
                    ? await AcquireLeaseAsync(state, stoppingToken)
                    : await ProcessHeldLeaseAsync(state, stoppingToken);

                if (decision is LoopDecision.Stop)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await ShutdownAsync(state.Held, state.AuthorityDenied);

            if (state.Held is not null)
            {
                assignedRun?.Clear(state.Held);
            }
        }
    }

    private async Task<LoopDecision> ServiceRegistrationAsync(
        WorkerLoopState state,
        CancellationToken stoppingToken)
    {
        // Liveness of the registration is independent of holding a lease: an idle worker must stay ready to be
        // offered one. A lost or unconfirmed registration is re-registered rather than assumed, and a Control Plane
        // that says Draining ends the loop.
        if (timeProvider.GetUtcNow() < state.NextRegistrationBeat)
        {
            return LoopDecision.Continue;
        }

        var beat = await BeatRegistrationAsync(stoppingToken);
        if (beat is RegistrationBeatOutcome.Draining)
        {
            return LoopDecision.Stop;
        }

        if (beat is RegistrationBeatOutcome.Unavailable)
        {
            await DelayAsync(options.PollInterval, stoppingToken);
            return LoopDecision.Skip;
        }

        state.NextRegistrationBeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
        return LoopDecision.Continue;
    }

    private async Task RunCleanupIfDueAsync(WorkerLoopState state, CancellationToken stoppingToken)
    {
        // Reclaiming a finished run's namespace is independent of holding a lease: an idle Worker still has cleanup
        // work waiting, and holding reclaim behind a claim would let finished namespaces accumulate while the queue
        // is empty. SPEC §11.2, LC-13.
        if (workspaces is null || timeProvider.GetUtcNow() < state.NextWorkspacePass)
        {
            return;
        }

        await DrainCleanupAsync(stoppingToken);
        state.NextWorkspacePass = timeProvider.GetUtcNow() + workspaces.ReconcileInterval;
    }

    private async Task<LoopDecision> AcquireLeaseAsync(
        WorkerLoopState state,
        CancellationToken stoppingToken)
    {
        if (await RetryWorkspaceStopsAsync(stoppingToken))
        {
            state.AuthorityDenied = true;
            return LoopDecision.Stop;
        }

        state.Held = await TryClaimAsync(stoppingToken);

        // A fresh grant is a fresh run for this worker, so the cursor restarts. The Control Plane decides what is
        // still deliverable; a completed command is never repeated even when the cursor goes back to zero. SPEC §16.4.
        state.Cursor = 0;

        if (state.Held is null)
        {
            return LoopDecision.Continue;
        }

        // The control surface must be able to speak for the run as soon as the Worker owns it: the Job that starts
        // the Supervisor is rendered from this lease. SPEC §11.3, ADR-0045.
        state.Held = WithControlSurface(state.Held);
        return workspaces is null
            ? LoopDecision.Continue
            : await ApplyProvisioningAsync(state, stoppingToken);
    }

    private async Task<LoopDecision> ProcessHeldLeaseAsync(
        WorkerLoopState state,
        CancellationToken stoppingToken)
    {
        if (state.Held is not { } previousHold)
        {
            return LoopDecision.Continue;
        }
        var renewed = await RenewOrLoseAsync(previousHold, stoppingToken);
        if (renewed is null)
        {
            return await HandleLostLeaseAsync(state, previousHold, stoppingToken);
        }

        state.Held = WithControlSurface(renewed);

        if (workspaces is not null)
        {
            var provisionDecision = await ApplyProvisioningAsync(state, stoppingToken);
            if (provisionDecision is not LoopDecision.Continue)
            {
                return provisionDecision;
            }
        }

        if (workspaces is not null && finishes is not null)
        {
            var terminalDecision = await ObserveTerminalJobAsync(state.Held, workspaces, finishes, stoppingToken);
            if (terminalDecision is TerminalJobDecision.DropLease)
            {
                assignedRun?.Clear(state.Held);
                state.Held = null;
                state.Cursor = 0;
                return LoopDecision.Continue;
            }

            if (terminalDecision is TerminalJobDecision.AuthorityDenied)
            {
                state.AuthorityDenied = true;
                return LoopDecision.Stop;
            }
        }

        var currentHold = state.Held;
        var (nextHeld, nextCursor) = await PollCommandsAsync(currentHold, state.Cursor, stoppingToken);
        if (nextHeld is null
            && await StopWorkspaceAsync(currentHold, stoppingToken) is WorkspaceStopResult.AuthorityDenied)
        {
            // Keep the current hold so shutdown can retry; a denied stop is not a released lease.
            state.AuthorityDenied = true;
            return LoopDecision.Stop;
        }

        state.Held = nextHeld;
        state.Cursor = nextCursor;
        return LoopDecision.Continue;
    }

    private async Task<LoopDecision> HandleLostLeaseAsync(
        WorkerLoopState state,
        WorkerLease previousHold,
        CancellationToken stoppingToken)
    {
        // A fenced or unconfirmed heartbeat ends the hold. Stop the old epoch before forgetting it, so a new holder
        // cannot find the Pod alive; the epoch in the name makes this safe even if a newer holder already rendered
        // its own Job (SPEC §11.3, §16.8, §19).
        if (await StopWorkspaceAsync(previousHold, stoppingToken) is WorkspaceStopResult.AuthorityDenied)
        {
            // Shutdown retries with a token that cannot cancel and only releases after a confirmed stop.
            state.AuthorityDenied = true;
            return LoopDecision.Stop;
        }

        assignedRun?.Clear(previousHold);
        state.Held = null;
        return LoopDecision.Continue;
    }

    private async Task<LoopDecision> ApplyProvisioningAsync(
        WorkerLoopState state,
        CancellationToken stoppingToken)
    {
        if (state.Held is not { } held)
        {
            return LoopDecision.Continue;
        }
        var provision = await ProvisionWorkspaceAsync(held, stoppingToken);
        if (provision is ProvisionDecision.Keep)
        {
            return LoopDecision.Continue;
        }

        if (provision is ProvisionDecision.Drop)
        {
            if (await StopWorkspaceAsync(held, stoppingToken) is WorkspaceStopResult.AuthorityDenied)
            {
                // Keep the lease so ShutdownAsync retries the stop; it will not release unless the stop is confirmed
                // (SPEC §16.8, §19).
                state.AuthorityDenied = true;
                return LoopDecision.Stop;
            }

            assignedRun?.Clear(held);
            state.Held = null;
            return LoopDecision.Continue;
        }

        state.AuthorityDenied = true;
        if (await StopWorkspaceAsync(held, stoppingToken) is WorkspaceStopResult.Stopped)
        {
            await ReleaseAsync(held);
            assignedRun?.Clear(held);
            state.Held = null;
        }

        return LoopDecision.Stop;
    }

    private enum LoopDecision
    {
        Continue,
        Skip,
        Stop,
    }

    private sealed class WorkerLoopState(DateTimeOffset now)
    {
        public DateTimeOffset NextRegistrationBeat { get; set; } = now;

        public DateTimeOffset NextWorkspacePass { get; set; } = now;

        public WorkerLease? Held { get; set; }

        public long Cursor { get; set; }

        public bool AuthorityDenied { get; set; }
    }

    private async Task<TerminalJobDecision> ObserveTerminalJobAsync(
        WorkerLease held,
        WorkspaceReconciler workspace,
        IRunFinishClient finishes,
        CancellationToken stoppingToken)
    {
        WorkspaceAgentJobStatus status;
        try
        {
            status = await workspace.ObserveAgentJobAsync(held, stoppingToken);
        }
        catch (WorkspaceAuthorityDeniedException ex)
        {
            // The cluster refused the read, so this Worker can no longer manage the attempt it holds. That is the same
            // fail-closed posture every other cluster mutation takes, not a transient error to retry (SPEC §19, ADR-0028).
            logger.LogCritical(
                ex,
                "The cluster denied reading the agent Job for run {RunId}; taking no new work. SPEC §19, ADR-0028.",
                held.RunId);
            return TerminalJobDecision.AuthorityDenied;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Could not observe the agent Job for run {RunId}; leaving the lease held and retrying. SPEC §19 LC-09.",
                held.RunId);
            return TerminalJobDecision.KeepHolding;
        }

        var outcome = status.State switch
        {
            WorkspaceAgentJobState.Succeeded => AgentRunOutcome.Completed,
            WorkspaceAgentJobState.Failed => AgentRunOutcome.Failed,
            _ => (AgentRunOutcome?)null,
        };

        if (outcome is null)
        {
            return TerminalJobDecision.KeepHolding;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Agent Job for run {RunId} reached {State}; reporting {Outcome}. {Detail}",
                held.RunId,
                status.State,
                outcome,
                status.Detail ?? string.Empty);
        }

        var report = await finishes.ReportFinishedAsync(held, outcome.Value, stoppingToken);
        if (report is RunFinishOutcome.Unavailable)
        {
            return TerminalJobDecision.KeepHolding;
        }

        if (report is RunFinishOutcome.Fenced)
        {
            // A fenced report means this Worker no longer holds the run, so it must not release a lease it does not own.
            // It still stops this epoch's Job so no stale Pod outlives the attempt. Keep the held state after a
            // transient stop failure so the next observation retries the stop before the lease is dropped
            // (SPEC §11.3, §16.8).
            var fencedStop = await StopWorkspaceAsync(held, stoppingToken);
            if (fencedStop is WorkspaceStopResult.AuthorityDenied)
            {
                return TerminalJobDecision.AuthorityDenied;
            }

            if (fencedStop is WorkspaceStopResult.Failed)
            {
                return TerminalJobDecision.KeepHolding;
            }

            return TerminalJobDecision.DropLease;
        }

        var stopped = await StopWorkspaceAsync(held, stoppingToken);
        if (stopped is WorkspaceStopResult.AuthorityDenied)
        {
            return TerminalJobDecision.AuthorityDenied;
        }

        if (stopped is WorkspaceStopResult.Failed)
        {
            // Do not release a lease while the old Job may still be alive. Shutdown/cleanup will retry the stop.
            return TerminalJobDecision.KeepHolding;
        }

        await ReleaseAsync(held);
        return TerminalJobDecision.DropLease;
    }

    private enum TerminalJobDecision
    {
        KeepHolding,
        DropLease,
        AuthorityDenied,
    }

    /// <summary>
    /// Stops the Worker when the cluster denies it the authority to manage attempt namespaces, before it
    /// registers or claims anything. A Worker that looked healthy but could not provision would hold runs it
    /// cannot start, and the alternative — falling back to another namespace — is the substitution the spec
    /// forbids. SPEC §19, ADR-0028.
    /// </summary>
    private async Task CheckWorkspaceAuthorityAsync(CancellationToken stoppingToken)
    {
        if (workspaces is null)
        {
            return;
        }

        var refusal = await workspaces.CheckAuthorityAsync(stoppingToken);
        if (refusal is not null)
        {
            logger.LogCritical(
                "Workspace provisioning is enabled but the cluster will not let this Worker provision: {Refusal}. Refusing to start; it must not fall back to another namespace (SPEC §19, ADR-0028).",
                refusal);
            throw new InvalidOperationException(
                $"Worker '{options.WorkerId}' cannot provision attempt workspaces: {refusal} It must not start and pretend to take work (SPEC §19, ADR-0028).");
        }
    }

    /// <summary>
    /// Registers before the first claim and stops the Worker when the Control Plane will not confirm
    /// it. Idling as healthy without a registration is the silent failure SPEC §19 LC-09 forbids: the
    /// worker would look alive while being refused every claim. ADR-0025.
    /// </summary>
    private async Task RegisterAtStartupAsync(CancellationToken stoppingToken)
    {
        var registration = await workers.RegisterAsync(WorkerState.Ready, stoppingToken);

        if (registration.Outcome is WorkerRegistrationOutcome.Refused)
        {
            logger.LogError("Could not register with the Control Plane; refusing to start. SPEC §19 LC-09.");
            throw new InvalidOperationException(
                $"Worker '{options.WorkerId}' could not register with the Control Plane, so it must not start and pretend to take work (SPEC §19 LC-09).");
        }

        // Accepted but not Ready means the platform kept an Unready verdict. Starting a worker that can
        // never be offered work is the same silent failure as starting unregistered, so it stops too.
        if (!registration.CanClaim)
        {
            logger.LogError(
                "Registered but the platform assigns {State}; refusing to start. SPEC §19 LC-09, ADR-0025.",
                registration.State);
            throw new InvalidOperationException(
                $"Worker '{options.WorkerId}' registered but the Control Plane assigns {registration.State}, so it must not start and pretend to take work (SPEC §19 LC-09, ADR-0025).");
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Registered as {WorkerId}.", options.WorkerId);
        }
    }

    /// <summary>
    /// Sends one registration heartbeat and reports whether the Worker should keep running. A heartbeat
    /// the platform does not confirm is re-registered once; if that also fails, the caller waits and
    /// asks again rather than taking work on an unconfirmed identity. A <c>Draining</c> answer ends the
    /// loop, because a draining worker takes no new work (ADR-0025).
    /// </summary>
    private async Task<RegistrationBeatOutcome> BeatRegistrationAsync(CancellationToken stoppingToken)
    {
        var state = await workers.HeartbeatAsync(stoppingToken);

        if (state is null)
        {
            // Re-registration answers with the assigned state, not just success: the platform may have
            // kept an Unready verdict, and the loop must not read acceptance as permission to claim.
            // ADR-0025.
            var reRegistered = await workers.RegisterAsync(WorkerState.Ready, stoppingToken);
            if (!reRegistered.CanClaim)
            {
                logger.LogWarning("Registration heartbeat and re-registration did not confirm readiness; taking no new work.");
                return RegistrationBeatOutcome.Unavailable;
            }

            state = WorkerState.Ready;
        }

        if (state is WorkerState.Draining)
        {
            logger.LogInformation("Control Plane assigned Draining; stopping after releasing any lease.");
            return RegistrationBeatOutcome.Draining;
        }

        if (state is WorkerState.Unready)
        {
            // Unready is the platform's verdict, not something this Worker can clear by asking again:
            // it stops claiming and waits rather than re-registering itself Ready. SPEC §16.3, ADR-0025.
            logger.LogWarning("Control Plane marked this worker Unready; taking no new work.");
            return RegistrationBeatOutcome.Unavailable;
        }

        return RegistrationBeatOutcome.Ready;
    }

    private enum ProvisionDecision
    {
        Keep,
        Drop,
        FailClosed,
    }

    /// <summary>
    /// Provisions or converges the held run's workspace, mapping the reconciler's outcome onto what the loop
    /// must do with the lease. A fenced answer is "drop the lease", not an exception: it is the ordinary case
    /// the fence exists for. An authority denial is "fail closed" — the loop stops rather than falling back to
    /// another namespace (SPEC §11.3, §19, ADR-0028).
    /// </summary>
    private async Task<ProvisionDecision> ProvisionWorkspaceAsync(
        WorkerLease held,
        CancellationToken stoppingToken)
    {
        var fence = LeaseFence(held, stoppingToken);
        var outcome = await workspaces!.EnsureAsync(held, fence, stoppingToken);

        switch (outcome)
        {
            case WorkspaceProvisionOutcome.Provisioned or WorkspaceProvisionOutcome.Unrecorded:
                // Unrecorded still means the namespace exists; the next pass records it. The loop keeps the
                // lease so it can keep converging rather than giving up a run it provisioned.
                return ProvisionDecision.Keep;

            case WorkspaceProvisionOutcome.Fenced:
                logger.LogWarning(
                    "Lost run {RunId} while provisioning its workspace; dropping the lease.",
                    held.RunId);
                return ProvisionDecision.Drop;

            case WorkspaceProvisionOutcome.AuthorityDenied:
                return ProvisionDecision.FailClosed;

            case WorkspaceProvisionOutcome.Retry:
                // A transient cluster failure: keep the lease and retry next pass, exactly as an unreachable
                // Control Plane during a pull leaves the hold in place. SPEC §19 LC-09.
                return ProvisionDecision.Keep;

            case WorkspaceProvisionOutcome.Refused:
                // The render refused this lease. Dropping it lets the Control Plane decide the run's fate; a
                // configuration-wide fault is caught by startup validation, so this is one lease, not the host.
                logger.LogWarning(
                    "The fixed workspace template refused run {RunId}; dropping the lease instead of faulting the Worker. SPEC §16.8, §19.",
                    held.RunId);
                return ProvisionDecision.Drop;

            default:
                throw new InvalidOperationException($"Unhandled workspace outcome {outcome}.");
        }
    }

    /// <summary>
    /// The fence between the workspace apply and the record: a lease heartbeat. The Control Plane decides with
    /// <c>Lease.CheckWrite</c> whether the epoch is still current, so the two sides cannot disagree about who
    /// holds the run. A fenced or unconfirmed beat is reported as "no longer held" — the safe direction for a
    /// mutation that is about to be recorded. SPEC §11.3.
    /// </summary>
    private WorkspaceFence LeaseFence(WorkerLease held, CancellationToken stoppingToken) =>
        async _ =>
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return false;
            }

            var (outcome, _) = await leases.HeartbeatAsync(held, stoppingToken);
            return outcome is LeaseCallOutcome.Accepted;
        };

    /// <summary>
    /// Reclaims finished runs' namespaces, bounded per pass. A failure is logged and left for the next pass: the
    /// run keeps its outcome and its Failed cleanup status, and the reconciler retries, which is LC-13's retry
    /// path rather than an error that ends the loop. SPEC §11.2, LC-13.
    /// </summary>
    private async Task DrainCleanupAsync(CancellationToken stoppingToken)
    {
        try
        {
            await workspaces!.CleanupAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Workspace cleanup pass failed; the next pass retries. SPEC §11.2, LC-13.");
        }
    }

    /// <summary>
    /// Retries stops that failed transiently. Called only while no lease is held, so a stop that consumes its timeout
    /// cannot delay the heartbeat of a live run. Returns whether the cluster refused the retry for authority, which makes
    /// the loop fail closed rather than keep claiming while it cannot remove an old Job. SPEC §16.8, §19.
    /// </summary>
    private async Task<bool> RetryWorkspaceStopsAsync(CancellationToken stoppingToken)
    {
        if (workspaces is null)
        {
            return false;
        }

        try
        {
            return await workspaces.RetryStopsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Retrying a stop failed; it stays queued for a later pass. SPEC §16.8, §19.");
            return false;
        }
    }

    /// <summary>
    /// Deletes and awaits the attempt's Job and Secret when workspace provisioning is enabled. Idempotent, so a stop
    /// after a fenced apply or a terminal pull is safe even when nothing was created. The result decides whether a
    /// lease may be released (SPEC §16.8, §19).
    /// </summary>
    private Task<WorkspaceStopResult> StopWorkspaceAsync(WorkerLease held, CancellationToken cancellationToken) =>
        workspaces is null ? Task.FromResult(WorkspaceStopResult.Stopped) : workspaces.StopAsync(held, cancellationToken);

    /// <summary>
    /// Releases a lease the loop is abandoning, using a token that cannot cancel so a stopping Worker does not
    /// leave a live lease behind. SPEC §11.3, §19.
    /// </summary>
    private async Task ReleaseAsync(WorkerLease held) =>
        await leases.ReleaseAsync(held, CancellationToken.None);

    /// <summary>
    /// Marks the Worker draining, gives up any lease, then deregisters — with a token that cannot
    /// cancel, so a stopping Worker does not leave a live lease or a ready registration behind.
    /// SPEC §11.3, §19, ADR-0025.
    /// </summary>
    private async Task ShutdownAsync(WorkerLease? held, bool authorityDenied)
    {
        var stopped = true;
        if (held is not null)
        {
            // Stop before releasing: the next holder must not be able to find this epoch's Pod alive. The stop uses a
            // token that cannot cancel, because shutdown still owes the cluster this mutation. If it cannot be
            // confirmed, the lease is deliberately left to expire rather than handed over with a live Pod (SPEC §16.8, §19).
            stopped = await StopWorkspaceAsync(held, CancellationToken.None) is WorkspaceStopResult.Stopped;
            if (!stopped)
            {
                logger.LogCritical(
                    "Could not confirm the attempt Job for run {RunId} is gone; not releasing lease {LeaseId}. It will expire rather than hand a live Pod to the next holder. SPEC §16.8, §19.",
                    held.RunId,
                    held.LeaseId);
            }
        }

        // A Worker that was refused authority reports Draining like any other shutdown, but it stops for a
        // different reason: it could not provision, so it takes no new work until an operator restores its
        // permission. The log says which, so an alert keyed on the two is not fooled. SPEC §19, ADR-0028.
        if (authorityDenied)
        {
            logger.LogError(
                "Stopping because the cluster denied this Worker the authority to manage attempt namespaces. It must not fall back to another namespace; restore its RBAC and restart. SPEC §19, ADR-0028.");
        }

        await workers.RegisterAsync(WorkerState.Draining, CancellationToken.None);

        if (held is not null && stopped)
        {
            await leases.ReleaseAsync(held, CancellationToken.None);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Released lease {LeaseId} on shutdown.", held.LeaseId);
            }
        }

        await workers.DeregisterAsync(CancellationToken.None);
    }

    /// <summary>
    /// Asks for work once. A Control Plane that cannot be reached means no work is taken: the loop
    /// waits and asks again rather than reusing a stale view of the queue. SPEC §19 LC-09.
    /// </summary>
    /// <returns>The lease to hold, or <see langword="null"/> when nothing could be claimed.</returns>
    private async Task<WorkerLease?> TryClaimAsync(CancellationToken stoppingToken)
    {
        switch (await leases.ClaimAsync(stoppingToken))
        {
            case LeaseAcquisition.Acquired acquired:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Claimed run {RunId} at lease epoch {LeaseEpoch}.",
                        acquired.Lease.RunId,
                        acquired.Lease.LeaseEpoch);
                }

                return acquired.Lease;

            case LeaseAcquisition.NothingAvailable:
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("No run is available to claim; polling again in {Interval}.", options.PollInterval);
                }

                break;

            case LeaseAcquisition.NotReady notReady:
                // The platform answered a verdict, not an outage. Say which — an operator (or an alert
                // keyed on "unavailable") must not react to a healthy Control Plane as if it were down.
                // The registration heartbeat is the path that can change the verdict. SPEC §19, ADR-0025.
                logger.LogWarning(
                    "Not offered work because this worker is {Readiness}; the Control Plane is up. SPEC §19, ADR-0025.",
                    notReady.Reason);
                break;

            case LeaseAcquisition.Unavailable:
                logger.LogWarning("Control Plane unavailable; taking no new work. SPEC §19 LC-09.");
                break;
        }

        await DelayAsync(options.PollInterval, stoppingToken);
        return null;
    }

    /// <summary>
    /// Pulls the next batch on the held run and carries the cursor forward by what it acknowledged. A
    /// fenced pull ends the hold exactly as a fenced heartbeat does, because both answers mean the run is
    /// not this worker's any more. An unreachable Control Plane leaves the cursor where it was, so the
    /// next successful pull re-offers what was not acknowledged. SPEC §16.4, §11.3.
    /// </summary>
    /// <returns>The lease to keep holding (or <see langword="null"/> when it was lost), and the cursor.</returns>
    private async Task<(WorkerLease? Held, long Cursor)> PollCommandsAsync(
        WorkerLease held,
        long cursor,
        CancellationToken stoppingToken)
    {
        var outcome = await commands.PullAsync(held, cursor, stoppingToken);

        switch (outcome)
        {
            case CommandPullOutcome.Pulled pulled:
                if (pulled.Batch.Commands.Count == 0)
                {
                    if (pulled.Batch.HasMore)
                    {
                        return (held, cursor);
                    }

                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, cursor);
                }

                var advanced = await AcknowledgeAsync(held, pulled.Batch, cursor, stoppingToken);
                return (advanced.Held, advanced.Cursor);

            case CommandPullOutcome.Fenced:
                logger.LogWarning(
                    "Lost run {RunId}: the command pull for lease {LeaseId} was fenced.",
                    held.RunId,
                    held.LeaseId);
                return (null, cursor);

            case CommandPullOutcome.Unavailable:
                // Not proof the lease is lost, but not proof it is held either; the loop waits and asks
                // again rather than assuming it caught up. SPEC §19 LC-09.
                await DelayAsync(options.PollInterval, stoppingToken);
                return (held, cursor);

            default:
                throw new InvalidOperationException($"Unhandled pull outcome {outcome}.");
        }
    }

    /// <summary>
    /// Acknowledges each pulled command, then advances the cursor past the last one that succeeded. A
    /// failed acknowledgement stops the batch where it failed: a later command is not acknowledged past a
    /// gap, or a crash would skip the one that failed. A fenced answer ends the hold. SPEC §16.4.
    /// </summary>
    private async Task<(WorkerLease? Held, long Cursor)> AcknowledgeAsync(
        WorkerLease held,
        CommandBatch batch,
        long cursor,
        CancellationToken stoppingToken)
    {
        var advanced = cursor;

        foreach (var command in batch.Commands)
        {
            // The report is the adapter's answer, not a constant: Applied only when the adapter confirmed it
            // applied the instruction, Failed with the adapter's code when it refused, and Acknowledged only when
            // there is no adapter to hand the command to. SPEC §12.3, §16.3, §16.4.
            var report = await ApplyAsync(command, stoppingToken);
            var outcome = await commands.AcknowledgeAsync(held, command.CommandId, report, stoppingToken);

            switch (outcome)
            {
                case CommandAcknowledgementOutcome.Accepted:
                    advanced = command.Sequence;
                    break;

                case CommandAcknowledgementOutcome.Fenced:
                    logger.LogWarning(
                        "Lost run {RunId} while acknowledging command {CommandId}; dropping the lease.",
                        held.RunId,
                        command.CommandId);
                    return (null, advanced);

                case CommandAcknowledgementOutcome.Refused:
                case CommandAcknowledgementOutcome.Unavailable:
                    // The control plane answered but did not record it, or was unreachable. The cursor
                    // stays behind this command so the next pull re-offers it. SPEC §16.4.
                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, advanced);

                default:
                    throw new InvalidOperationException($"Unhandled acknowledgement outcome {outcome}.");
            }
        }

        return (held, advanced);
    }

    /// <summary>
    /// Hands one command to the runtime and maps the adapter's answer onto the report the Control Plane records.
    /// With no dispatcher configured there is nothing that can apply a command, so the honest report is
    /// <c>Acknowledged</c> — received but not handed over — rather than a fabricated <c>Applied</c>.
    /// SPEC §12.3, §16.3.
    /// </summary>
    private async Task<CommandReport> ApplyAsync(WorkerCommand command, CancellationToken stoppingToken)
    {
        if (dispatcher is null)
        {
            return CommandReport.Acknowledged();
        }

        var application = await dispatcher.DispatchAsync(command.ToRuntimeCommand(), stoppingToken);

        return application.Outcome switch
        {
            CommandApplicationOutcome.Applied => CommandReport.Applied(application.Detail),
            CommandApplicationOutcome.Refused => CommandReport.Failed(
                application.ErrorCode ?? RuntimeErrorCodes.AdapterUnavailable,
                application.Detail),
            var outcome => throw new InvalidOperationException($"Unhandled command application outcome {outcome}."),
        };
    }

    /// <summary>
    /// Attaches the per-run capability the Supervisor must present and records it with the assignment. The capability is
    /// a deterministic function of the held tuple and the Worker's own credential, so a renewal or restart keeps the same
    /// value and the purpose-built Secret converges rather than rotating under a live Supervisor. When no control
    /// surface is wired, the lease is returned unchanged.
    /// SPEC §11.3, ADR-0045.
    /// </summary>
    private WorkerLease WithControlSurface(WorkerLease lease)
    {
        if (assignedRun is null)
        {
            return lease;
        }

        var capability = ControlSurfaceCapability.For(options, lease);
        assignedRun.Assign(lease, capability);
        return lease with { ControlSurfaceToken = capability };
    }

    /// <summary>
    /// Renews a held lease and returns it, or returns <see langword="null"/> when the worker no longer
    /// holds the run. A fenced or unconfirmed lease is dropped rather than reused: continuing to act
    /// on a lease the Control Plane did not confirm is the partitioned-worker failure the fence exists
    /// to prevent. SPEC §11.3.
    /// </summary>
    private async Task<WorkerLease?> RenewOrLoseAsync(WorkerLease held, CancellationToken stoppingToken)
    {
        await DelayAsync(options.HeartbeatInterval, stoppingToken);
        if (stoppingToken.IsCancellationRequested)
        {
            // Shutdown owns this lease now; renewing it would only delay the release below.
            return held;
        }

        var (outcome, expiresAt) = await leases.HeartbeatAsync(held, stoppingToken);

        switch (outcome)
        {
            case LeaseCallOutcome.Accepted:
                return held with { ExpiresAt = expiresAt ?? held.ExpiresAt };

            case LeaseCallOutcome.Fenced:
                logger.LogWarning(
                    "Lost run {RunId}: lease {LeaseId} was fenced at epoch {LeaseEpoch}.",
                    held.RunId,
                    held.LeaseId,
                    held.LeaseEpoch);

                // The Control Plane already gave the run to somebody else, so there is nothing of
                // ours to release; ending the loop's hold is all that is left to do.
                return null;

            case LeaseCallOutcome.Unavailable:
                // Unreachable Control Plane: stop treating the run as held. The lease will lapse on
                // the Control Plane's side, and the next claim starts from what it reports.
                logger.LogWarning("Control Plane unavailable while renewing lease {LeaseId}; dropping it.", held.LeaseId);
                return null;

            default:
                throw new InvalidOperationException($"Unhandled heartbeat outcome {outcome}.");
        }
    }

    /// <summary>
    /// Waits, and returns quietly when shutdown is requested, so the loop's condition — not an
    /// exception — ends the run.
    /// </summary>
    private async Task DelayAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(interval, timeProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }
}
