namespace Boundwright.Contracts.GitHub;

/// <summary>
/// The one consensus rule: an <c>APPROVED</c> review on the current head SHA and a green required check on that
/// same SHA. A stale SHA is ignored rather than inherited, so a force-push cannot keep an old approval alive;
/// anything else that is decisive starts another developer round. SPEC §5 steps 7–9.
/// </summary>
/// <remarks>
/// The newest decisive review wins. A comment, a pending review, or a dismissed review does not erase an earlier
/// approval or rejection, because GitHub keeps the earlier verdict in force. A review is decisive only when it is
/// <see cref="PullRequestReviewState.Approved"/> or <see cref="PullRequestReviewState.ChangesRequested"/>.
/// When <paramref name="submittedAfter"/> is supplied, a review submitted before that instant is ignored as well:
/// that is how the loop excludes an approval the developer posted on its own pull request before the reviewer run
/// existed. GitHub reports <c>submitted_at</c> to the second while the run start is sub-second, so the bound is
/// truncated to the second and a review in that same second is rejected: without sub-second data it could have
/// been posted before the start. A review after that second is accepted. A review without a submission time cannot
/// be bound to the reviewer and is ignored.
/// </remarks>
public static class ReviewConsensus
{
    /// <param name="submittedAfter">
    /// The reviewer run's start instant, or <see langword="null"/> when the caller has no run to bind to.
    /// </param>
    public static ReviewConsensusDecision Decide(
        IReadOnlyList<PullRequestReview>? reviews,
        string observedHeadSha,
        PullRequestCheckState checkState,
        DateTimeOffset? submittedAfter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observedHeadSha);

        var reviewBound = submittedAfter is { } instant
            ? TruncateToSecond(instant)
            : (DateTimeOffset?)null;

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

            if (review.SubmittedAt is not { } submittedAt
                || reviewBound is { } bound && submittedAt <= bound)
            {
                // A verdict posted before this reviewer run cannot be its judgment. The developer holds write
                // access on its own pull request, so an earlier approval must not satisfy consensus. SPEC §5 step 7.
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

    /// <summary>
    /// GitHub's <c>submitted_at</c> has second precision, so a sub-second run start is rounded down before the
    /// comparison. The comparison is inclusive, which rejects a review in the same second as the start: that review
    /// could have preceded the run, and GitHub gives no finer ordering. SPEC §5 step 7.
    /// </summary>
    private static DateTimeOffset TruncateToSecond(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
}
