using Boundwright.Contracts.GitHub;

namespace Boundwright.ControlPlane.Persistence;

/// <summary>
/// The platform's durable observation of one run's branch and open pull request, keyed by the run. A run has at
/// most one row: a later observation, including one after a force-push, replaces the earlier one rather than
/// appending a history the loop would have to choose from. The row is deliberately separate from
/// <see cref="AgentRunRecord"/> because it is a fact read from GitHub, not a lifecycle transition, and a failed
/// read records a reason rather than pretending the branch has no pull request. SPEC §11.4, §12.3, LC-06.
/// </summary>
public sealed class RunPullRequestRecord
{
    public long RunId { get; set; }

    /// <summary>The branch's head SHA, or null when the observation is unavailable. Never an empty value.</summary>
    public string? BranchHeadSha { get; set; }

    /// <summary>The open pull request's number, or null when the branch has no open one.</summary>
    public int? PullRequestNumber { get; set; }

    public string? PullRequestUrl { get; set; }

    /// <summary>The pull request's head SHA, which a force-push can change independently of the branch ref read.</summary>
    public string? PullRequestHeadSha { get; set; }

    public PullRequestCheckState? CheckState { get; set; }

    /// <summary>When GitHub answered the observation. A newer answer replaces an older one.</summary>
    public DateTimeOffset? ObservedAt { get; set; }

    /// <summary>The last instant an observation was attempted, successful or not.</summary>
    public DateTimeOffset? AttemptedAt { get; set; }

    /// <summary>
    /// When this run may next be observed: the retry bound after a transient failure, or the refresh bound after a
    /// success. A permanent failure leaves it null because the answer cannot change by asking again.
    /// </summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>Why the observation is absent. Null exactly when <see cref="BranchHeadSha"/> is set.</summary>
    public string? UnavailableReason { get; set; }

    public RunPullRequestState ToDomain()
    {
        if (BranchHeadSha is { Length: > 0 } branchHeadSha && ObservedAt is { } observedAt)
        {
            return new RunPullRequestState(
                new RunPullRequestObservation(
                    branchHeadSha,
                    PullRequestNumber,
                    PullRequestUrl,
                    PullRequestHeadSha,
                    CheckState ?? PullRequestCheckState.Unknown,
                    observedAt),
                null,
                AttemptedAt);
        }

        return new RunPullRequestState(
            null,
            UnavailableReason ?? "The recorded observation is incomplete.",
            AttemptedAt);
    }
}
