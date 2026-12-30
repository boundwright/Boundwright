using Boundwright.Worker.Workspace;
using Boundwright.Worker.Workspace.Cluster;

namespace Boundwright.Worker.Tests;

/// <summary>
/// A cluster seam that records what the reconciler applied and can be told to refuse, to fail, or to let a test
/// observe a mutation. It stands in for the Kubernetes client so create/converge/delete decisions are asserted
/// in CI without a cluster; a real K3s run is a separate, opt-in check (issue #33).
/// </summary>
public sealed class FakeWorkspaceCluster : IWorkspaceCluster
{
    public List<WorkspaceDesiredState> Applied { get; } = [];

    public List<string> Deleted { get; } = [];

    public List<(string AttemptId, long LeaseEpoch)> Stopped { get; } = [];

    public WorkspaceAgentJobStatus AgentJobStatus { get; set; } = WorkspaceAgentJobStatus.Running();

    /// <summary>Thrown by the next <see cref="ObserveAgentJobAsync"/>, to model an RBAC denial or a transient read failure.</summary>
    public Exception? ObserveThrows { get; set; }

    /// <summary>The authority refusal a startup probe reports, or null when every permission is present.</summary>
    public string? AuthorityRefusal { get; set; }

    /// <summary>Thrown by the next <see cref="ApplyAsync"/>, to model RBAC denial or a transient failure.</summary>
    public Exception? ApplyThrows { get; set; }

    /// <summary>Thrown by the next <see cref="DeleteAsync"/>.</summary>
    public Exception? DeleteThrows { get; set; }

    /// <summary>Thrown by the next <see cref="StopAsync"/>.</summary>
    public Exception? StopThrows { get; set; }

    /// <summary>Thrown by every stop, so a test can inspect the held lease before shutdown cleanup retries.</summary>
    public Exception? StopAlwaysThrows { get; set; }

    /// <summary>One failure per queued stop, so a test can model several timed-out retries.</summary>
    public Queue<Exception> StopFailures { get; } = new();

    /// <summary>Delay before a successful stop, so a test can exercise the retry pass's time budget.</summary>
    public TimeSpan StopDelay { get; set; }

    /// <summary>Called after a stop, so a test can prove it ran before the lease release.</summary>
    public Action? AfterStop { get; set; }

    /// <summary>Run after a successful apply, so a test can fence the worker between the apply and the record.</summary>
    public Func<Task>? AfterApply { get; set; }

    /// <summary>
    /// Number of <see cref="ApplyAsync"/> calls to run before checking the fence, so a test can model a lease lost
    /// mid-apply: the cluster stops before the next object group. Kept as the whole apply here — the real adapter
    /// checks between groups — so this records that the fence was consulted at all.
    /// </summary>
    public WorkspaceFence? LastFence { get; private set; }

    public Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken) =>
        Task.FromResult(AuthorityRefusal);

    public async Task ApplyAsync(WorkspaceDesiredState desired, WorkspaceFence fence, CancellationToken cancellationToken)
    {
        LastFence = fence;

        if (ApplyThrows is { } failure)
        {
            ApplyThrows = null;
            throw failure;
        }

        Applied.Add(desired);

        if (AfterApply is { } after)
        {
            await after();
        }
    }

    public async Task StopAsync(string attemptId, long leaseEpoch, CancellationToken cancellationToken)
    {
        if (StopAlwaysThrows is { } persistent)
        {
            throw persistent;
        }

        if (StopFailures.TryDequeue(out var queued))
        {
            throw queued;
        }

        if (StopThrows is { } failure)
        {
            StopThrows = null;
            throw failure;
        }

        if (StopDelay > TimeSpan.Zero)
        {
            await Task.Delay(StopDelay, cancellationToken);
        }

        Stopped.Add((attemptId, leaseEpoch));
        AfterStop?.Invoke();
    }

    public Task DeleteAsync(string workspaceId, CancellationToken cancellationToken)
    {
        if (DeleteThrows is { } failure)
        {
            DeleteThrows = null;
            throw failure;
        }

        Deleted.Add(workspaceId);
        return Task.CompletedTask;
    }

    public Task<WorkspaceAgentJobStatus> ObserveAgentJobAsync(
        string attemptId,
        long leaseEpoch,
        CancellationToken cancellationToken)
    {
        if (ObserveThrows is { } failure)
        {
            ObserveThrows = null;
            throw failure;
        }

        return Task.FromResult(AgentJobStatus);
    }
}
