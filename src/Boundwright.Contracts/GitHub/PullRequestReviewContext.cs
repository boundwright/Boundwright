namespace Boundwright.Contracts.GitHub;

/// <summary>
/// What the platform read from GitHub to run one review round: the pull request's current head, its diff, and the
/// reviews and review comments currently recorded on it. The diff and every body are untrusted text. The head is
/// GitHub's answer at read time, not the cached observation, so a force-push cannot pair a new diff with an old
/// SHA. SPEC §5 steps 7–9, §11.4.
/// </summary>
/// <param name="PullRequestNumber">The reviewed pull request.</param>
/// <param name="HeadSha">The pull request head SHA GitHub returned with this read.</param>
/// <param name="Diff">The pull request's unified diff, as GitHub rendered it.</param>
/// <param name="Reviews">Every review GitHub returned, in the order GitHub returned it.</param>
/// <param name="Comments">Every review comment GitHub returned.</param>
public sealed record PullRequestReviewContext(
    int PullRequestNumber,
    string HeadSha,
    string Diff,
    IReadOnlyList<PullRequestReview> Reviews,
    IReadOnlyList<PullRequestReviewComment> Comments);
