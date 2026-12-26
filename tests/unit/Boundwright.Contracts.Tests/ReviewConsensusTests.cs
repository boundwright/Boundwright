using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Tasks;

namespace Boundwright.Contracts.Tests;

/// <summary>
/// The consensus rule is a pure function: an approval bound to the observed head SHA plus a green check on that
/// SHA, with a stale verdict ignored rather than inherited. SPEC §5 step 7.
/// </summary>
public sealed class ReviewConsensusTests
{
    private const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void An_approval_on_the_observed_head_with_a_green_check_is_consensus()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Head)],
            Head,
            PullRequestCheckState.Success);

        Assert.Equal(ReviewConsensusDecision.Approved, decision);
    }

    [Fact]
    public void An_approval_on_another_sha_is_stale_and_is_never_an_approval()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Other)],
            Head,
            PullRequestCheckState.Success);

        Assert.Equal(ReviewConsensusDecision.StaleVerdict, decision);
    }

    [Theory]
    [InlineData(PullRequestCheckState.Pending)]
    [InlineData(PullRequestCheckState.Unknown)]
    public void An_approval_waits_while_the_required_check_is_not_green(PullRequestCheckState checkState)
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Head)],
            Head,
            checkState);

        Assert.Equal(ReviewConsensusDecision.AwaitingVerdict, decision);
    }

    [Fact]
    public void An_approval_with_a_failed_check_requests_rework()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Head)],
            Head,
            PullRequestCheckState.Failure);

        Assert.Equal(ReviewConsensusDecision.ChangesRequested, decision);
    }

    [Fact]
    public void A_changes_requested_review_requests_rework()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.ChangesRequested, Head)],
            Head,
            PullRequestCheckState.Success);

        Assert.Equal(ReviewConsensusDecision.ChangesRequested, decision);
    }

    [Fact]
    public void An_approval_submitted_before_the_reviewer_run_is_not_consensus()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Head)],
            Head,
            PullRequestCheckState.Success,
            submittedAfter: DateTimeOffset.UnixEpoch.AddMinutes(1));

        Assert.Equal(ReviewConsensusDecision.AwaitingVerdict, decision);
    }

    [Fact]
    public void An_approval_in_the_same_second_as_the_reviewer_start_is_not_consensus()
    {
        var decision = ReviewConsensus.Decide(
            [Review(PullRequestReviewState.Approved, Head)],
            Head,
            PullRequestCheckState.Success,
            submittedAfter: DateTimeOffset.UnixEpoch.AddMilliseconds(900));

        Assert.Equal(ReviewConsensusDecision.AwaitingVerdict, decision);
    }

    [Fact]
    public void A_review_without_a_submission_time_is_not_bound_to_the_reviewer()
    {
        var review = Review(PullRequestReviewState.Approved, Head) with { SubmittedAt = null };

        Assert.Equal(
            ReviewConsensusDecision.AwaitingVerdict,
            ReviewConsensus.Decide([review], Head, PullRequestCheckState.Success));
    }

    [Fact]
    public void The_newest_decisive_review_wins_and_a_comment_does_not_erase_it()
    {
        var review = Review(PullRequestReviewState.Approved, Head) with
        {
            ReviewId = 1,
            SubmittedAt = DateTimeOffset.UnixEpoch,
        };
        var comment = Review(PullRequestReviewState.Commented, Head) with
        {
            ReviewId = 2,
            SubmittedAt = DateTimeOffset.UnixEpoch.AddMinutes(1),
        };

        var decision = ReviewConsensus.Decide([review, comment], Head, PullRequestCheckState.Success);

        Assert.Equal(ReviewConsensusDecision.Approved, decision);
    }

    [Fact]
    public void A_later_changes_requested_review_replaces_an_earlier_approval()
    {
        var approval = Review(PullRequestReviewState.Approved, Head) with
        {
            ReviewId = 1,
            SubmittedAt = DateTimeOffset.UnixEpoch,
        };
        var changes = Review(PullRequestReviewState.ChangesRequested, Head) with
        {
            ReviewId = 2,
            SubmittedAt = DateTimeOffset.UnixEpoch.AddMinutes(1),
        };

        var decision = ReviewConsensus.Decide([approval, changes], Head, PullRequestCheckState.Success);

        Assert.Equal(ReviewConsensusDecision.ChangesRequested, decision);
    }

    [Fact]
    public void No_decisive_review_is_awaiting_a_verdict()
    {
        Assert.Equal(
            ReviewConsensusDecision.AwaitingVerdict,
            ReviewConsensus.Decide([], Head, PullRequestCheckState.Success));
        Assert.Equal(
            ReviewConsensusDecision.AwaitingVerdict,
            ReviewConsensus.Decide(
                [Review(PullRequestReviewState.Commented, Head)],
                Head,
                PullRequestCheckState.Success));
        Assert.Equal(
            ReviewConsensusDecision.AwaitingVerdict,
            ReviewConsensus.Decide(
                [Review(PullRequestReviewState.Dismissed, Head)],
                Head,
                PullRequestCheckState.Success));
    }

    [Fact]
    public void The_loop_roles_are_distinct_agent_definition_shaped_ids()
    {
        Assert.NotEqual(LoopAgentIds.Developer, LoopAgentIds.Reviewer);
        Assert.DoesNotContain(" ", LoopAgentIds.Developer, StringComparison.Ordinal);
        Assert.DoesNotContain(" ", LoopAgentIds.Reviewer, StringComparison.Ordinal);
    }

    private static PullRequestReview Review(PullRequestReviewState state, string commitId) => new(
        ReviewId: 1,
        Author: "octocat",
        State: state,
        CommitId: commitId,
        Body: null,
        SubmittedAt: DateTimeOffset.UnixEpoch);
}
