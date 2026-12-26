using Boundwright.Contracts.GitHub;

namespace Boundwright.ControlPlane.RunObservations;

/// <summary>
/// The persistence and read boundary for a run's observed pull request. Observation is separate from lifecycle
/// reconciliation: it reads GitHub, writes one row keyed by the run, and never changes the run's state. A failed
/// read is stored with its reason, because an absent observation must not be mistaken for "no pull request".
/// SPEC §11.4, §12.3, LC-06.
/// </summary>
public interface IRunObservationStore
{
    /// <summary>
    /// Observes one finished run and replaces its recorded observation. A successful read records the branch head
    /// SHA and the open pull request's number, URL, head SHA, and check state; an unavailable read clears those
    /// fields and records why. Returns whether a row changed.
    /// </summary>
    Task<bool> ObserveAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Observes up to <paramref name="maxRuns"/> finished runs that have no observation, whose retry is due, or
    /// whose successful observation is due for refresh, and returns how many rows changed. Each run is read and
    /// written independently, so one failure does not stop the pass.
    /// </summary>
    Task<int> ObservePendingAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken);

    /// <summary>
    /// The current observation for a run in the caller's project, or null when none has been attempted. The project
    /// predicate is part of the query, so another project's observation is the same miss an unknown run is.
    /// SPEC §12.3, ADR-0030.
    /// </summary>
    Task<RunPullRequestState?> FindAsync(long runId, long projectId, CancellationToken cancellationToken);
}
