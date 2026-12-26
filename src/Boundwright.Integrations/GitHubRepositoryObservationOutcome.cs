namespace Boundwright.Integrations;

/// <summary>
/// What reading a run's bound branch from GitHub produced. A successful observation always names the branch
/// head SHA; a branch with no open pull request is still an observation, with no pull request. An unavailable
/// read carries a reason and no SHA at all, so an empty value can never be mistaken for "no pull request".
/// SPEC §11.4, §12.3, LC-06.
/// </summary>
public abstract record GitHubRepositoryObservationOutcome
{
    private GitHubRepositoryObservationOutcome()
    {
    }

    /// <summary>The branch was read. <paramref name="PullRequest"/> is null when the branch has no open one.</summary>
    public sealed record Observed(string BranchHeadSha, GitHubPullRequest? PullRequest) : GitHubRepositoryObservationOutcome;

    /// <summary>
    /// GitHub could not be read, or the run has no repository or branch to read. <paramref name="Retryable"/> is
    /// false for an answer that cannot change on its own — a missing branch, an unusable repository binding, or a
    /// disabled integration — so the observer does not retry a permanent state forever.
    /// </summary>
    public sealed record Unavailable(string Reason, bool Retryable = true) : GitHubRepositoryObservationOutcome;
}
