namespace Boundwright.Contracts.GitHub;

/// <summary>
/// One pull-request review comment. The body and the file location are untrusted text read from GitHub; the
/// platform only relays them into the next developer run's instruction and never executes them. SPEC §5 step 9,
/// §11.4.
/// </summary>
/// <param name="CommentId">GitHub's comment id, used only for stable ordering when a timestamp is absent.</param>
/// <param name="Author">The GitHub login that wrote the comment, when GitHub supplied one.</param>
/// <param name="Path">The file the comment is attached to, or null for a conversation comment.</param>
/// <param name="Line">The line the comment is attached to, or null when GitHub supplied none.</param>
/// <param name="Body">The comment text. Untrusted input. SPEC §11.4.</param>
/// <param name="CreatedAt">When GitHub recorded the comment, when supplied.</param>
public sealed record PullRequestReviewComment(
    long CommentId,
    string? Author,
    string? Path,
    int? Line,
    string Body,
    DateTimeOffset? CreatedAt);
