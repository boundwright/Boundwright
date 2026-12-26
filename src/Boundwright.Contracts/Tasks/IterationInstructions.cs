using System.Globalization;
using System.Text;
using Boundwright.Contracts.GitHub;

namespace Boundwright.Contracts.Tasks;

/// <summary>
/// The platform-authored instructions the loop gives its two roles. They carry the evidence the role needs and
/// never a credential: a reviewer gets the pull request, its head SHA, and the developer run's diff; the next
/// developer gets the pull request's review comments read from GitHub. SPEC §5 steps 7–9, §11.4.
/// </summary>
/// <remarks>
/// The diff, review bodies, and comments are untrusted text from a repository. They are delimited as evidence and
/// never interpreted by the Control Plane; the agent reads them as part of its instruction. SPEC §11.4.
/// </remarks>
public static class IterationInstructions
{
    /// <summary>
    /// The reviewer's instruction: the pull request it must review, the exact head SHA the verdict is bound to, and
    /// the developer run's diff. SPEC §5 step 7.
    /// </summary>
    public static string ForReviewer(
        long taskId,
        long round,
        int pullRequestNumber,
        string headSha,
        string diff)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);
        ArgumentNullException.ThrowIfNull(diff);

        var builder = new StringBuilder();
        builder.Append("Review pull request #").Append(pullRequestNumber.ToString(CultureInfo.InvariantCulture))
            .Append(" for task ").Append(taskId.ToString(CultureInfo.InvariantCulture))
            .Append(", round ").Append(round.ToString(CultureInfo.InvariantCulture)).AppendLine(".");
        builder.Append("Review only the commit at head SHA ").Append(headSha).AppendLine(".");
        builder.AppendLine("Approve only when the change is correct and the required check is green on that SHA; otherwise request changes.");
        builder.AppendLine();
        builder.AppendLine("Developer diff:");
        builder.AppendLine("---BEGIN DIFF---");
        builder.AppendLine(diff);
        builder.AppendLine("---END DIFF---");

        return builder.ToString();
    }

    /// <summary>
    /// The next developer round's instruction: the task's own instruction plus the previous round's review verdict,
    /// review bodies, and review comments. The comments come from GitHub, so the agents' pull-request conversation
    /// is the channel rather than an in-container conversation. SPEC §5 step 9.
    /// </summary>
    public static string ForDeveloperRework(
        string taskInstruction,
        long round,
        int pullRequestNumber,
        string headSha,
        IReadOnlyList<PullRequestReview>? reviews,
        IReadOnlyList<PullRequestReviewComment>? comments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskInstruction);
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);

        var builder = new StringBuilder();
        builder.AppendLine(taskInstruction);
        builder.AppendLine();
        builder.Append("Rework round ").Append(round.ToString(CultureInfo.InvariantCulture))
            .Append(" on pull request #").Append(pullRequestNumber.ToString(CultureInfo.InvariantCulture))
            .Append(" at head SHA ").Append(headSha).AppendLine(".");
        builder.AppendLine("Address the review feedback below, then push the updated branch.");

        if (reviews is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("Review verdicts:");
            foreach (var review in reviews
                .Where(static r => r.State is PullRequestReviewState.Approved or PullRequestReviewState.ChangesRequested)
                .OrderBy(r => r.SubmittedAt ?? DateTimeOffset.MinValue)
                .ThenBy(r => r.ReviewId))
            {
                builder.Append("- ").Append(review.State).Append(" by ")
                    .Append(review.Author ?? "unknown").Append(" at ").Append(review.CommitId);
                if (!string.IsNullOrWhiteSpace(review.Body))
                {
                    builder.Append(": ").Append(review.Body);
                }

                builder.AppendLine();
            }
        }

        if (comments is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("Review comments:");
            foreach (var comment in comments
                .OrderBy(c => c.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(c => c.CommentId))
            {
                builder.Append("- ");
                if (!string.IsNullOrWhiteSpace(comment.Path))
                {
                    builder.Append(comment.Path);
                    if (comment.Line is { } line)
                    {
                        builder.Append(':').Append(line.ToString(CultureInfo.InvariantCulture));
                    }

                    builder.Append(" — ");
                }

                builder.Append(comment.Body).Append(" (").Append(comment.Author ?? "unknown").AppendLine(")");
            }
        }

        return builder.ToString();
    }
}
