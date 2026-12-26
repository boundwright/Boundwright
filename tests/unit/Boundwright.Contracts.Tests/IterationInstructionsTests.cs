using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Tasks;

namespace Boundwright.Contracts.Tests;

/// <summary>
/// The platform-authored loop instructions carry the evidence each role needs: the reviewer gets the pull request,
/// head SHA, and diff; the next developer gets the review comments read from GitHub. SPEC §5 steps 7–9.
/// </summary>
public sealed class IterationInstructionsTests
{
    [Fact]
    public void The_reviewer_instruction_names_the_pull_request_head_sha_and_diff()
    {
        var instruction = IterationInstructions.ForReviewer(
            taskId: 42,
            round: 2,
            pullRequestNumber: 7,
            headSha: "abcdef",
            diff: "diff --git a/a.cs b/a.cs");

        Assert.Contains("#7", instruction, StringComparison.Ordinal);
        Assert.Contains("abcdef", instruction, StringComparison.Ordinal);
        Assert.Contains("diff --git a/a.cs b/a.cs", instruction, StringComparison.Ordinal);
        Assert.Contains("task 42", instruction, StringComparison.Ordinal);
        Assert.Contains("round 2", instruction, StringComparison.Ordinal);
    }

    [Fact]
    public void The_rework_instruction_carries_the_original_instruction_and_review_comments()
    {
        var reviews = new[]
        {
            new PullRequestReview(
                ReviewId: 1,
                Author: "reviewer",
                State: PullRequestReviewState.ChangesRequested,
                CommitId: "abcdef",
                Body: "Please split the parser.",
                SubmittedAt: DateTimeOffset.UnixEpoch),
        };
        var comments = new[]
        {
            new PullRequestReviewComment(
                CommentId: 2,
                Author: "reviewer",
                Path: "src/Parser.cs",
                Line: 12,
                Body: "This branch is unreachable.",
                CreatedAt: DateTimeOffset.UnixEpoch.AddMinutes(1)),
        };

        var instruction = IterationInstructions.ForDeveloperRework(
            taskInstruction: "Add a parser.",
            round: 2,
            pullRequestNumber: 7,
            headSha: "abcdef",
            reviews,
            comments);

        Assert.Contains("Add a parser.", instruction, StringComparison.Ordinal);
        Assert.Contains("Please split the parser.", instruction, StringComparison.Ordinal);
        Assert.Contains("src/Parser.cs:12", instruction, StringComparison.Ordinal);
        Assert.Contains("This branch is unreachable.", instruction, StringComparison.Ordinal);
        Assert.Contains("#7", instruction, StringComparison.Ordinal);
        Assert.Contains("abcdef", instruction, StringComparison.Ordinal);
    }
}
