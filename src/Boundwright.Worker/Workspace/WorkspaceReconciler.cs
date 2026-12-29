using System.Collections.Concurrent;
using Boundwright.ControlPlaneClients;
using Boundwright.Worker.ControlPlane;
using Boundwright.Worker.Workspace.Cluster;
using Microsoft.Extensions.Options;

namespace Boundwright.Worker.Workspace;

/// <summary>
/// The Worker's workspace lifecycle reconciler: provisions the namespace, PVC, quota, and network policies for
/// the run it currently leases, then converges — a re-claim, a restart, or a second pass re-applies the same
/// fixed template rather than creating a second namespace. It is not a generic controller and accepts no
/// arbitrary PodSpec, Secret, or manifest (SPEC §16.8, ADR-0028).
/// </summary>
/// <remarks>
/// It acts only for the run the loop currently holds, at the epoch it holds. The fence between the render and
/// the record is a lease heartbeat, whose verdict the Control Plane decides with <c>Lease.CheckWrite</c> — the
/// one predicate both sides share — so a Worker that lost the run mid-apply stops before recording anything the
/// new holder would have to reconcile (SPEC §11.3). Cluster authority is proved at startup and again on every
/// mutation: a denial fails the Worker closed rather than falling back to another namespace (SPEC §19).
/// </remarks>
public sealed class WorkspaceReconciler(
    IWorkspaceCluster cluster,
    WorkspaceProvisioner provisioner,
    WorkspaceCleanupService cleanup,
    WorkspaceTemplate template,
    IOptions<WorkspaceOptions> options,
    ILogger<WorkspaceReconciler> logger)
{
    private readonly WorkspaceProgress _progress = new();

    // A stop that failed transiently is retried on a later pass while this process stays alive. This queue is
    // deliberately in-memory: the durable signal is the lease expiring, and the attempt namespace's eventual deletion is
    // the backstop if the process exits first. It never substitutes for that durability, and it is drained only while
    // the loop holds no lease, so a slow retry cannot cost a live lease its heartbeat (SPEC §16.8, §19).
    private readonly ConcurrentDictionary<(string AttemptId, long LeaseEpoch), byte> _pendingStops = new();

    /// <summary>
    /// Proves, before the Worker registers or claims anything, that it may create and delete namespaces and the
    /// objects they hold. A Worker that cannot is unready and takes no new work; it must not fall back to an
    /// existing namespace or a broader scope. Returns the refusal, or <see langword="null"/> when authority is
    /// present. SPEC §19, ADR-0028.
    /// </summary>
    public async Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return null;
        }

        try
        {
            return await cluster.CheckAuthorityAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or k8s.Autorest.HttpOperationException && !cancellationToken.IsCancellationRequested)
        {
            return $"the cluster could not be reached to prove namespace authority: {ex.Message}";
        }
    }

    /// <summary>
    /// Ensures the held run's workspace exists and is recorded. Called by the loop after a claim and before it
    /// treats the run as ready to receive commands. A result of <see cref="WorkspaceProvisionOutcome.Fenced"/>
    /// means the loop must drop the lease; <see cref="WorkspaceProvisionOutcome.AuthorityDenied"/> means the
    /// Worker must stop claiming (SPEC §19, ADR-0028).
    /// </summary>
    /// <param name="fence">
    /// The lease fence the provisioner re-checks between the apply and the record. The loop supplies a call
    /// that heartbeats the lease, so the answer is the Control Plane's, not this process's.
    /// </param>
    public async Task<WorkspaceProvisionOutcome> EnsureAsync(
        WorkerLease held,
        WorkspaceFence fence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);

        // Once this process has applied and recorded the workspace for this run at this epoch, another poll of
        // the same lease need not re-apply it. The marker is derivable from the Control Plane's record and loses
        // no decision when dropped, so it is the only in-process state permitted here (AGENTS.md rule 4). A fresh
        // claim at a higher epoch is a different (run, epoch) pair and is not skipped.
        if (_progress.IsDone(held.RunId, held.LeaseEpoch))
        {
            return new WorkspaceProvisionOutcome.Provisioned(AttemptWorkspaceNames.Namespace(held.AttemptId));
        }

        var outcome = await provisioner.ProvisionAsync(
            held,
            template,
            fence,
            cancellationToken);

        switch (outcome)
        {
            case WorkspaceProvisionOutcome.Provisioned:
                _progress.MarkDone(held.RunId, held.LeaseEpoch);
                break;

            case WorkspaceProvisionOutcome.Fenced:
                _progress.Reset();
                break;

            case WorkspaceProvisionOutcome.AuthorityDenied denied:
                logger.LogCritical(
                    "Workspace authority denied for run {RunId}: {Detail}. The Worker takes no new work. SPEC §19, ADR-0028.",
                    held.RunId,
                    denied.Detail);
                break;

            case WorkspaceProvisionOutcome.Refused refused:
                logger.LogError(
                    "The fixed workspace template refused run {RunId}: {Detail}. The lease is dropped. SPEC §16.8, §19.",
                    held.RunId,
                    refused.Detail);
                break;

            default:
                // Unrecorded or Retry: the next pass re-applies the same desired state and records again.
                break;
        }

        return outcome;
    }

    /// <summary>
    /// Reads the agent Job for a held epoch so the Worker can turn a Kubernetes terminal state into the fenced run
    /// finish report. The cluster seam owns the Kubernetes interpretation; this class only scopes it to the held attempt.
    /// </summary>
    public Task<WorkspaceAgentJobStatus> ObserveAgentJobAsync(
        WorkerLease held,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);
        return cluster.ObserveAgentJobAsync(held.AttemptId, held.LeaseEpoch, cancellationToken);
    }

    /// <summary>
    /// Deletes and awaits this epoch's Job and its Secret. The loop calls this before it releases a lease, before it
    /// forgets a fenced lease, and on shutdown, so a new holder cannot find the old Pod alive. A failed or denied stop is
    /// recorded for a later retry and is never reported as success: the caller must not release a lease on that answer
    /// (SPEC §16.8, §19).
    /// </summary>
    public async Task<WorkspaceStopResult> StopAsync(WorkerLease held, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);

        var key = (held.AttemptId, held.LeaseEpoch);
        try
        {
            await cluster.StopAsync(held.AttemptId, held.LeaseEpoch, cancellationToken);
            _pendingStops.TryRemove(key, out _);
            return WorkspaceStopResult.Stopped;
        }
        catch (WorkspaceAuthorityDeniedException ex)
        {
            _pendingStops[key] = 0;
            logger.LogCritical(
                ex,
                "The cluster denied stopping attempt Job for run {RunId} at epoch {LeaseEpoch}; taking no new work and retrying the stop. SPEC §16.8, §19.",
                held.RunId,
                held.LeaseEpoch);
            return WorkspaceStopResult.AuthorityDenied;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _pendingStops[key] = 0;
            logger.LogWarning(
                ex,
                "Stopping attempt Job for run {RunId} at epoch {LeaseEpoch} failed; the stop is retried on a later pass. SPEC §16.8, §19.",
                held.RunId,
                held.LeaseEpoch);
            return WorkspaceStopResult.Failed;
        }
        finally
        {
            // A stopped attempt must re-apply if this process somehow holds the same run again.
            _progress.Reset();
        }
    }

    /// <summary>
    /// Retries stops that failed earlier, independent of whether the run has reached terminal cleanup. A fenced or lost
    /// lease can have no cleanup record, so this is the only path that removes its old Job and Secret. It is safe to
    /// retry an older epoch after a new holder has started: the names carry the epoch. The loop calls this only when it
    /// holds no lease, so a stop can consume its timeout without delaying a heartbeat of a live run. At most
    /// <see cref="WorkspaceOptions.MaxCleanupPerPass"/> retries run per call, and the whole call shares one
    /// <see cref="WorkspaceOptions.StopTimeout"/> budget, so it cannot overshoot by a whole stop. The method returns
    /// whether any retry was refused for authority so the caller can fail closed.
    /// </summary>
    public async Task<bool> RetryStopsAsync(CancellationToken cancellationToken)
    {
        var authorityDenied = false;

        // The count bound is not the real constraint: one stop can consume the whole StopTimeout. Give the whole pass
        // one StopTimeout budget and cancel the in-flight stop at the boundary, so a burst of timed-out retries cannot
        // outlast the registration heartbeat.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(options.Value.StopTimeout);

        foreach (var key in _pendingStops.Keys.Take(options.Value.MaxCleanupPerPass))
        {
            if (budget.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await cluster.StopAsync(key.AttemptId, key.LeaseEpoch, budget.Token);
                _pendingStops.TryRemove(key, out _);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The pass budget expired with this stop still queued; a later pass retries it.
                break;
            }
            catch (WorkspaceAuthorityDeniedException ex)
            {
                // The caller fails closed on the first denial; more critical lines for the same refusal add no signal.
                authorityDenied = true;
                logger.LogCritical(
                    ex,
                    "The cluster still denies stopping attempt {AttemptId} at epoch {LeaseEpoch}; keeping it queued. SPEC §16.8, §19.",
                    key.AttemptId,
                    key.LeaseEpoch);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex,
                    "Retrying the stop for attempt {AttemptId} at epoch {LeaseEpoch} failed again; keeping it queued. SPEC §16.8, §19.",
                    key.AttemptId,
                    key.LeaseEpoch);
            }
        }

        return authorityDenied;
    }

    /// <summary>
    /// Drains finished runs' workspaces, bounded by <see cref="WorkspaceOptions.MaxCleanupPerPass"/>, so a
    /// backlog drains in bounded steps rather than holding the Worker for minutes. Operator configuration,
    /// never a request field. SPEC §19, LC-13.
    /// </summary>
    public Task<int> CleanupAsync(CancellationToken cancellationToken) =>
        cleanup.CleanupAsync(options.Value.MaxCleanupPerPass, cancellationToken);

    /// <summary>
    /// How often the loop converges a held workspace and drains cleanup work. Operator configuration.
    /// </summary>
    public TimeSpan ReconcileInterval => options.Value.ReconcileInterval;
}
