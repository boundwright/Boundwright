using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Runtime;
using Boundwright.ControlPlaneClients;

namespace Boundwright.Supervisor;

/// <summary>
/// The Supervisor's assigned-run loop: start the adapter for the run the Worker holds, report it running so the Control
/// Plane moves <c>Starting → Running</c> through the Worker, then pull the run's commands, apply each to the adapter,
/// and report what the adapter said. It never claims and holds no Control Plane credential; a Worker that cannot answer
/// is a refusal, because a Supervisor that cannot report is one whose run nobody can end. SPEC §6.2, §11.2, §11.3,
/// §16.4, §19 LC-09, ADR-0045.
/// </summary>
/// <remarks>
/// This is the small process inside the agent image, not a coding engine: the Worker holds the lease and owns the
/// registration, while the semantic work belongs to <see cref="IAgentRunHost"/>'s adapter. The Supervisor reports
/// <c>CommandApplied</c> only on a real <c>Applied</c> from the adapter; a refusal ends the delivery <c>Failed</c> with
/// the adapter's code, which the Control Plane records as an observed <c>CommandFailed</c>. It never promotes an agent
/// claim to an observation (SPEC §11.4).
/// </remarks>
public sealed class SupervisorLoop(
    ILeaseClient leases,
    IRunStartClient starts,
    IRunFinishClient finishes,
    ICommandClient commands,
    IWorkerClient workers,
    WorkerLease assignment,
    IAgentRunHost host,
    SupervisorControlSurfaceOptions options,
    TimeProvider timeProvider,
    ILogger<SupervisorLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        // The Worker's registration is the one this assignment belongs to. Confirming it before the first call is what
        // makes an unreachable Worker a startup refusal rather than a started adapter nobody can report. SPEC §19
        // LC-09, ADR-0025, ADR-0045.
        await ConfirmAssignmentAsync(stoppingToken);

        var nextRegistrationBeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
        WorkerLease? held = assignment;
        Task<AgentRunCompletion>? completion = null;
        var cursor = 0L;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (timeProvider.GetUtcNow() >= nextRegistrationBeat)
                {
                    var beat = await BeatRegistrationAsync(stoppingToken);
                    if (beat is RegistrationBeatOutcome.Draining)
                    {
                        break;
                    }

                    if (beat is RegistrationBeatOutcome.Unavailable)
                    {
                        await DelayAsync(options.PollInterval, stoppingToken);
                        continue;
                    }

                    nextRegistrationBeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
                }

                if (held is null)
                {
                    break;
                }

                if (completion is null)
                {
                    held = await StartAndReportAsync(held, stoppingToken);
                    completion = held is null ? null : host.CompletionFor(held.RunId);
                    continue;
                }

                if (completion.IsCompleted)
                {
                    // The adapter ended on its own. Report the result while the Worker still holds the run, so the
                    // next round can begin instead of waiting for the deadline to end work that is already done.
                    held = await FinishAndReleaseAsync(held, await completion, stoppingToken);
                    completion = null;
                    continue;
                }

                var (nextHeld, nextCursor) = await PollCommandsAsync(held, cursor, stoppingToken);
                held = nextHeld;
                cursor = nextCursor;

                if (held is null)
                {
                    completion = null;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await ShutdownAsync(held);
        }
    }

    /// <summary>
    /// Confirms that the Worker's registration is live for this assignment, and refuses to start when it is not. A
    /// Supervisor that started with an unreachable Worker would look healthy while being refused every call — the
    /// silent failure SPEC §19 LC-09 forbids. SPEC §19, ADR-0025, ADR-0045.
    /// </summary>
    private async Task ConfirmAssignmentAsync(CancellationToken stoppingToken)
    {
        var state = await workers.HeartbeatAsync(stoppingToken);

        if (state is null)
        {
            logger.LogError("Could not confirm the Worker's registration; refusing to start. SPEC §19 LC-09.");
            throw new InvalidOperationException(
                $"Supervisor could not confirm the Worker's registration for run {assignment.RunId}, so it must not start and pretend to take work (SPEC §19 LC-09).");
        }

        if (state is WorkerState.Draining)
        {
            logger.LogError("The Worker is Draining; refusing to start a new assigned run. SPEC §19.");
            throw new InvalidOperationException(
                $"The Worker is Draining, so it will not speak for the assigned run {assignment.RunId} (SPEC §19).");
        }

        if (state is WorkerState.Unready)
        {
            logger.LogWarning("The Worker is Unready; the assigned run is not work the platform is offering now. SPEC §19, ADR-0025.");
        }
    }

    /// <summary>
    /// Sends one registration heartbeat and reports whether the Supervisor should keep running. A beat the Worker does
    /// not confirm is retried after a poll interval; a <c>Draining</c> answer ends the loop. An <c>Unready</c> verdict is
    /// logged but does not stop a run the Worker already holds: readiness gates new claims, not an existing assignment.
    /// SPEC §19, ADR-0025, ADR-0045.
    /// </summary>
    private async Task<RegistrationBeatOutcome> BeatRegistrationAsync(CancellationToken stoppingToken)
    {
        var state = await workers.HeartbeatAsync(stoppingToken);

        if (state is null)
        {
            logger.LogWarning("The Worker heartbeat was not confirmed; taking no further run action until it is.");
            return RegistrationBeatOutcome.Unavailable;
        }

        if (state is WorkerState.Draining)
        {
            logger.LogInformation("The Worker is Draining; stopping after reporting the assigned run's result.");
            return RegistrationBeatOutcome.Draining;
        }

        if (state is WorkerState.Unready)
        {
            logger.LogWarning("The Worker is Unready; continuing the assigned run it already holds. SPEC §19, ADR-0025.");
        }

        return RegistrationBeatOutcome.Ready;
    }

    /// <summary>
    /// Starts the adapter and reports the run running through the Worker. A report the Worker refuses or cannot confirm
    /// is not permission to keep working: the adapter is stopped and the assignment ended, because a run the platform
    /// does not see as running must not consume a session. A runtime that refuses to start ends the same way. The report
    /// is what lets a later reconciler end the run, so this is also the step that keeps the run from being stuck.
    /// SPEC §11.2, §11.3, §16.7.
    /// </summary>
    private async Task<WorkerLease?> StartAndReportAsync(WorkerLease held, CancellationToken stoppingToken)
    {
        var start = await host.StartAsync(
            new AgentRunAssignment
            {
                RunId = held.RunId,
                TaskId = held.TaskId,
                AttemptId = held.AttemptId,
                LeaseEpoch = held.LeaseEpoch,
                RequirementsRevision = held.RequirementsRevision,
                RepositoryUrl = held.RepositoryUrl,
                Branch = held.Branch,
                Instruction = held.Instruction,
                AttemptToken = held.AttemptToken,
                SteerKey = held.SteerKey,
            },
            stoppingToken);

        if (!start.Started)
        {
            logger.LogWarning(
                "Runtime refused to start run {RunId}: {ErrorCode} {Detail}. Ending the assignment. SPEC §16.3.",
                held.RunId,
                start.ErrorCode,
                start.Detail);
            await ReleaseAsync(held);
            return null;
        }

        var outcome = await starts.ReportRunningAsync(held, stoppingToken);
        if (outcome is RunStartOutcome.Accepted)
        {
            return held;
        }

        logger.LogWarning("Run start report for {RunId} was {Outcome}; stopping the session. SPEC §11.3.", held.RunId, outcome);
        await host.StopAsync(held.RunId, CancellationToken.None);
        await ReleaseAsync(held);
        return null;
    }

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
                    if (!pulled.Batch.HasMore)
                    {
                        await DelayAsync(options.PollInterval, stoppingToken);
                    }

                    return (held, cursor);
                }

                return await ApplyBatchAsync(held, pulled.Batch, cursor, stoppingToken);

            case CommandPullOutcome.Fenced:
                logger.LogWarning("Lost run {RunId}: the command pull was fenced. SPEC §11.3.", held.RunId);
                await host.StopAsync(held.RunId, CancellationToken.None);
                return (null, cursor);

            case CommandPullOutcome.Unavailable:
                await DelayAsync(options.PollInterval, stoppingToken);
                return (held, cursor);

            default:
                throw new InvalidOperationException($"Unhandled pull outcome {outcome}.");
        }
    }

    /// <summary>
    /// Applies each pulled command and reports the adapter's answer. The cursor advances only past a command the
    /// Control Plane recorded, so a failed report re-offers the command rather than skipping it — at-least-once, as
    /// SPEC §16.4 requires. A permanent refusal is still reported once; the Control Plane then stops re-offering it.
    /// </summary>
    private async Task<(WorkerLease? Held, long Cursor)> ApplyBatchAsync(
        WorkerLease held,
        CommandBatch batch,
        long cursor,
        CancellationToken stoppingToken)
    {
        var advanced = cursor;

        foreach (var command in batch.Commands)
        {
            var application = await host.DispatchAsync(command.RunId, command.ToRuntimeCommand(), stoppingToken);
            var report = application.Outcome switch
            {
                CommandApplicationOutcome.Applied => CommandReport.Applied(application.Detail),
                CommandApplicationOutcome.Refused => CommandReport.Failed(
                    application.ErrorCode ?? RuntimeErrorCodes.AdapterUnavailable,
                    application.Detail),
                var other => throw new InvalidOperationException($"Unhandled command application outcome {other}."),
            };

            var outcome = await commands.AcknowledgeAsync(held, command.CommandId, report, stoppingToken);

            switch (outcome)
            {
                case CommandAcknowledgementOutcome.Accepted:
                    advanced = command.Sequence;
                    break;

                case CommandAcknowledgementOutcome.Fenced:
                    logger.LogWarning("Lost run {RunId} while reporting command {CommandId}. SPEC §11.3.", held.RunId, command.CommandId);
                    await host.StopAsync(held.RunId, CancellationToken.None);
                    return (null, advanced);

                case CommandAcknowledgementOutcome.Refused:
                case CommandAcknowledgementOutcome.Unavailable:
                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, advanced);

                default:
                    throw new InvalidOperationException($"Unhandled acknowledgement outcome {outcome}.");
            }
        }

        return (held, advanced);
    }

    /// <summary>
    /// Reports the adapter's terminal result and ends the assignment. The report is sent before the Worker gives the
    /// run up; a refused or unconfirmed report is logged rather than turned into a success, and the session is stopped
    /// either way. The Worker owns the lease itself, so the release here is the assigned client's no-op rather than a
    /// second holder giving it away. SPEC §11.2, §11.3, §11.4, ADR-0045.
    /// </summary>
    private async Task<WorkerLease?> FinishAndReleaseAsync(
        WorkerLease held,
        AgentRunCompletion completion,
        CancellationToken stoppingToken)
    {
        if (completion.Outcome is AgentRunOutcome.Failed)
        {
            // A Failed result carries the adapter's redacted reason, including a dead stdout pump. The report has
            // only the outcome, so this log is where an operator can tell a non-zero exit from an unobservable one.
            // SPEC §11.2, §11.4.
            logger.LogWarning(
                "Run {RunId} failed: {Detail}.",
                held.RunId,
                completion.Detail ?? "The adapter did not report a reason");
        }

        var outcome = await finishes.ReportFinishedAsync(held, completion.Outcome, stoppingToken);

        if (outcome is RunFinishOutcome.Accepted)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Run {RunId} finished as {Outcome}.", held.RunId, completion.Outcome);
            }
        }
        else
        {
            logger.LogWarning(
                "Run finish report for {RunId} was {Outcome}; stopping the session. SPEC §11.3.",
                held.RunId,
                outcome);
        }

        await host.StopAsync(held.RunId, CancellationToken.None);
        await ReleaseAsync(held);
        return null;
    }

    private async Task ReleaseAsync(WorkerLease held) =>
        await leases.ReleaseAsync(held, CancellationToken.None);

    private async Task ShutdownAsync(WorkerLease? held)
    {
        if (held is not null)
        {
            // The Worker owns the lease and its registration. Stopping the adapter is the only thing this process must
            // do on the way out; releasing its own view is the assigned client's no-op. ADR-0045.
            await host.StopAsync(held.RunId, CancellationToken.None);
            await leases.ReleaseAsync(held, CancellationToken.None);
        }
    }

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
