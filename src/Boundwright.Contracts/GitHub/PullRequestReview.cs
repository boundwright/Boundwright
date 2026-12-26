namespace Boundwright.Contracts.GitHub;

/// <summary>
/// One review GitHub recorded on a pull request, read by the platform rather than accepted from an agent. The
/// target SHA is GitHub's <c>commit_id</c>: a verdict is bound to the commit it reviewed, so a force-push
/// invalidates it instead of inheriting it. SPEC §5 step 7, §11.4, §12.3.
/// </summary>
/// <param name="ReviewId">GitHub's review id, used only to order two reviews submitted at the same instant.</param>
/// <param name="Author">The GitHub login that submitted the review, when GitHub supplied one.</param>
/// <param name="State">The review's state, closed by <see cref="PullRequestReviewState"/>.</param>
/// <param name="CommitId">The pull-request head SHA the review targeted.</param>
/// <param name="Body">The review body, or null when GitHub supplied none. Untrusted text.</param>
/// <param name="SubmittedAt">When the review was submitted, or null for a pending review.</param>
public sealed record PullRequestReview(
    long ReviewId,
    string? Author,
    PullRequestReviewState State,
    string CommitId,
    string? Body,
    DateTimeOffset? SubmittedAt);
