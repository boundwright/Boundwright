namespace Boundwright.Contracts.GitHub;

/// <summary>
/// The consensus the dev↔review loop reaches from GitHub's own answers. It is deliberately a pure function over
/// reviews, the observed head SHA, and the check state, so the same rule is testable without a database, GitHub,
/// or a Control Plane instance. SPEC §5 steps 7–9.
/// </summary>
public enum ReviewConsensusDecision
{
    /// <summary>No decisive review, a still-pending check, or a non-decisive comment: keep waiting.</summary>
    AwaitingVerdict,

    /// <summary>The latest decisive review targeted a different SHA than the one observed now. Ignore it.</summary>
    StaleVerdict,

    /// <summary>An approval on the current head SHA, with the required check green on that SHA.</summary>
    Approved,

    /// <summary>A review that requested changes, or an approval whose required check failed.</summary>
    ChangesRequested,
}

/// <summary>
/// The one consensus rule: an <c>APPROVED</c> review on the current head SHA and a green required check on that
/// same SHA. A stale SHA is ignored rather than inherited, so a force-push cannot keep an old approval alive;
/// anything else that is decisive starts another developer round. SPEC §5 steps 7–9.
/// </summary>
/// <remarks>
/// The newest decisive review wins. A comment, a pending review, or a dismissed review does not erase an earlier
/// approval or rejection, because GitHub keeps the earlier verdict in force. A review is decisive only when it is
/// <see cref="PullRequestReviewState.Approved"/> or <see cref="PullRequestReviewState.ChangesRequested"/>.
/// </remarks>
public static class ReviewConsensus
{
    public static ReviewConsensusDecision Decide(
        IReadOnlyList<PullRequestReview>? reviews,
        string observedHeadSha,
        PullRequestCheckState checkState)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observedHeadSha);

        if (reviews is not { Count: > 0 })
        {
            return ReviewConsensusDecision.AwaitingVerdict;
        }

        foreach (var review in reviews
            .OrderByDescending(r => r.SubmittedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(r => r.ReviewId))
        {
            if (review.State is not (PullRequestReviewState.Approved or PullRequestReviewState.ChangesRequested))
            {
                continue;
            }

            if (!string.Equals(review.CommitId, observedHeadSha, StringComparison.Ordinal))
            {
                // A verdict on another commit is not evidence about this one. It is ignored rather than treated as
                // approval or as a request to rework: the reviewer has not yet judged the current head. SPEC §5 step 7.
                return ReviewConsensusDecision.StaleVerdict;
            }

            if (review.State == PullRequestReviewState.ChangesRequested)
            {
                return ReviewConsensusDecision.ChangesRequested;
            }

            return checkState switch
            {
                // The required check is green on the reviewed SHA: this is the consensus the loop may act on.
                PullRequestCheckState.Success => ReviewConsensusDecision.Approved,
                // An approval whose required check failed still needs work, so it is not consensus.
                PullRequestCheckState.Failure => ReviewConsensusDecision.ChangesRequested,
                // A pending or unknown check is not evidence either way; wait rather than start another round.
                _ => ReviewConsensusDecision.AwaitingVerdict,
            };
        }

        return ReviewConsensusDecision.AwaitingVerdict;
    }
}
