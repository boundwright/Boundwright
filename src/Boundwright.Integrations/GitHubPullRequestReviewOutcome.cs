using Boundwright.Contracts.GitHub;

namespace Boundwright.Integrations;

/// <summary>
/// What reading a pull request's review context from GitHub produced. A successful read always carries the diff
/// and whatever reviews and comments GitHub returned; an unavailable read carries a reason and no evidence, so a
/// missing answer is never mistaken for "no review yet". SPEC §5 step 9, §11.4.
/// </summary>
public abstract record GitHubPullRequestReviewOutcome
{
    private GitHubPullRequestReviewOutcome()
    {
    }

    /// <summary>GitHub answered with the pull request's diff, reviews, and review comments.</summary>
    public sealed record Observed(PullRequestReviewContext Context) : GitHubPullRequestReviewOutcome;

    /// <summary>
    /// GitHub could not be read, the run has an unusable repository binding, or the integration is disabled.
    /// <paramref name="Retryable"/> is false for an answer that cannot change by asking again. SPEC §12.3, LC-06.
    /// </summary>
    public sealed record Unavailable(string Reason, bool Retryable = true) : GitHubPullRequestReviewOutcome;
}
