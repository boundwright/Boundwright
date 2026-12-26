using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boundwright.Contracts.GitHub;
using Boundwright.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Boundwright.Integrations;

/// <summary>
/// Reads a run's bound branch, its open pull request, and that pull request's checks through GitHub's REST API.
/// It mints with <see cref="IGitHubTokenBroker.MintAttemptTokenAsync"/>, the exact call a lease claim makes, so
/// the observation carries the run's own repository scope and no broader credential. The response is a closed
/// outcome: a branch head SHA on success, or a reason on failure — never an empty or zero SHA. SPEC §11.4,
/// §18.1, §12.3, LC-06.
/// </summary>
/// <remarks>
/// The request URLs are built from the configured API root plus fixed path segments and escaped caller values,
/// the same discipline the token client uses. Response bodies are never logged or surfaced: they may echo
/// request metadata, and a reason only ever names the call and GitHub's status.
/// </remarks>
public sealed class GitHubRepositoryClient(
    IGitHubTokenBroker broker,
    IOptions<GitHubIntegrationOptions> integration,
    HttpClient httpClient,
    ILogger<GitHubRepositoryClient> logger) : IGitHubRepositoryClient
{
    private const string JsonMediaType = "application/vnd.github+json";
    private const string DiffMediaType = "application/vnd.github.v3.diff";
    private const string ApiVersion = "2022-11-28";

    public async Task<GitHubRepositoryObservationOutcome> ObserveAsync(
        string? repositoryUrl,
        string? branch,
        CancellationToken cancellationToken)
    {
        if (!integration.Value.Enabled)
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "GitHub integration is not configured, so the branch cannot be observed.");
        }

        if (GitHubRepositoryReference.Parse(repositoryUrl) is not { } repository)
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "The run's repository URL is not a canonical GitHub repository reference.",
                Retryable: false);
        }

        if (string.IsNullOrWhiteSpace(branch))
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "The run has no bound branch to observe.",
                Retryable: false);
        }

        InstallationToken token;
        try
        {
            token = await broker.MintAttemptTokenAsync(repository, cancellationToken);
        }
        catch (Exception ex) when (ex is GitHubIntegrationException
            or PrivateKeyRejectedException
            or HttpRequestException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not mint an installation token to observe a run's branch.");
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "The GitHub installation token could not be minted, so the branch was not observed.");
        }

        try
        {
            return await ReadAsync(repository, branch, token.Token, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            or JsonException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "GitHub could not be read while observing a run's branch.");
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "GitHub was unreachable while the branch was being observed.");
        }
    }

    public async Task<GitHubPullRequestReviewOutcome> ReadReviewContextAsync(
        string? repositoryUrl,
        int pullRequestNumber,
        CancellationToken cancellationToken)
    {
        if (!integration.Value.Enabled)
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "GitHub integration is not configured, so the pull request cannot be read.",
                Retryable: false);
        }

        if (GitHubRepositoryReference.Parse(repositoryUrl) is not { } repository)
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "The run's repository URL is not a canonical GitHub repository reference.",
                Retryable: false);
        }

        if (pullRequestNumber <= 0)
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "The pull request number is not positive.",
                Retryable: false);
        }

        InstallationToken token;
        try
        {
            token = await broker.MintAttemptTokenAsync(repository, cancellationToken);
        }
        catch (Exception ex) when (ex is GitHubIntegrationException
            or PrivateKeyRejectedException
            or HttpRequestException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not mint an installation token to read a pull request's review context.");
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "The GitHub installation token could not be minted, so the pull request was not read.");
        }

        try
        {
            return await ReadReviewContextAsync(repository, pullRequestNumber, token.Token, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            or JsonException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "GitHub could not be read while reading a pull request's review context.");
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "GitHub was unreachable while the pull request was being read.");
        }
    }

    [SuppressMessage(
        "Minor Code Smell",
        "S1075:URIs should not be hardcoded",
        Justification = "The slash joins two escaped path segments under the configured API root; it is not a URL.")]
    private async Task<GitHubPullRequestReviewOutcome> ReadReviewContextAsync(
        GitHubRepositoryReference repository,
        int pullRequestNumber,
        string token,
        CancellationToken cancellationToken)
    {
        var repositoryPath = Uri.EscapeDataString(repository.Owner) + "/" + Uri.EscapeDataString(repository.Name);
        var pullRequestPath = $"repos/{repositoryPath}/pulls/{pullRequestNumber.ToString(CultureInfo.InvariantCulture)}";

        var before = await ReadPullRequestHeadAsync(pullRequestPath, token, cancellationToken);
        if (before.Failure is { } beforeFailure)
        {
            return beforeFailure;
        }

        if (before.HeadSha is not { } beforeHead)
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "GitHub returned no pull request head to review.",
                Retryable: false);
        }

        using var diffResponse = await SendAsync(token, pullRequestPath, cancellationToken, DiffMediaType);
        if (!diffResponse.IsSuccessStatusCode)
        {
            var unavailable = StatusUnavailable("pull request diff", diffResponse);
            return new GitHubPullRequestReviewOutcome.Unavailable(unavailable.Reason, unavailable.Retryable);
        }

        var diff = await diffResponse.Content.ReadAsStringAsync(cancellationToken);

        var reviews = await ReadReviewsAsync(pullRequestPath, token, cancellationToken);
        if (reviews.Failure is { } reviewFailure)
        {
            return reviewFailure;
        }

        var comments = await ReadReviewCommentsAsync(pullRequestPath, token, cancellationToken);
        if (comments.Failure is { } commentFailure)
        {
            return commentFailure;
        }

        var after = await ReadPullRequestHeadAsync(pullRequestPath, token, cancellationToken);
        if (after.Failure is { } afterFailure)
        {
            return afterFailure;
        }

        if (after.HeadSha is not { } afterHead)
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "GitHub returned no pull request head after the review context was read.",
                Retryable: false);
        }

        if (!string.Equals(beforeHead, afterHead, StringComparison.Ordinal))
        {
            return new GitHubPullRequestReviewOutcome.Unavailable(
                "GitHub's pull request head moved while its review context was being read.",
                Retryable: true);
        }

        return new GitHubPullRequestReviewOutcome.Observed(new PullRequestReviewContext(
            pullRequestNumber,
            beforeHead,
            diff,
            reviews.Reviews,
            comments.Comments));
    }

    private async Task<HeadRead> ReadPullRequestHeadAsync(
        string pullRequestPath,
        string token,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(token, pullRequestPath, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var unavailable = StatusUnavailable("pull request", response);
            return HeadRead.Unavailable(unavailable.Reason, unavailable.Retryable);
        }

        var pullRequest = await response.Content.ReadFromJsonAsync<PullRequestPayload>(cancellationToken);
        return pullRequest?.Head?.Sha is { } headSha && IsSha(headSha)
            ? HeadRead.Complete(headSha)
            : HeadRead.Unavailable("GitHub returned a pull request without a valid head SHA.", retryable: false);
    }

    private async Task<ReviewsRead> ReadReviewsAsync(
        string pullRequestPath,
        string token,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maxPages = 10;
        var reviews = new List<PullRequestReview>();

        for (var page = 1; page <= maxPages; page++)
        {
            using var response = await SendAsync(
                token,
                $"{pullRequestPath}/reviews?per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var unavailable = StatusUnavailable("pull request reviews", response);
                return ReviewsRead.Unavailable(unavailable.Reason, unavailable.Retryable);
            }

            var payload = await response.Content.ReadFromJsonAsync<List<ReviewPayload>>(cancellationToken);
            if (payload is not { Count: > 0 })
            {
                return ReviewsRead.Complete(reviews);
            }

            reviews.AddRange(payload.Select(ToDomain));

            if (payload.Count < pageSize)
            {
                return ReviewsRead.Complete(reviews);
            }
        }

        using var probeResponse = await SendAsync(
            token,
            $"{pullRequestPath}/reviews?per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={(maxPages + 1).ToString(CultureInfo.InvariantCulture)}",
            cancellationToken);

        if (!probeResponse.IsSuccessStatusCode)
        {
            var unavailable = StatusUnavailable("pull request reviews", probeResponse);
            return ReviewsRead.Unavailable(unavailable.Reason, unavailable.Retryable);
        }

        var beyond = await probeResponse.Content.ReadFromJsonAsync<List<ReviewPayload>>(cancellationToken);
        return beyond is { Count: > 0 }
            ? ReviewsRead.Unavailable(
                "GitHub returned more pull request reviews than the bounded read covers.",
                retryable: false)
            : ReviewsRead.Complete(reviews);
    }

    private async Task<CommentsRead> ReadReviewCommentsAsync(
        string pullRequestPath,
        string token,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maxPages = 10;
        var comments = new List<PullRequestReviewComment>();

        for (var page = 1; page <= maxPages; page++)
        {
            using var response = await SendAsync(
                token,
                $"{pullRequestPath}/comments?per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var unavailable = StatusUnavailable("pull request review comments", response);
                return CommentsRead.Unavailable(unavailable.Reason, unavailable.Retryable);
            }

            var payload = await response.Content.ReadFromJsonAsync<List<ReviewCommentPayload>>(cancellationToken);
            if (payload is not { Count: > 0 })
            {
                return CommentsRead.Complete(comments);
            }

            comments.AddRange(payload.Select(ToDomain));

            if (payload.Count < pageSize)
            {
                return CommentsRead.Complete(comments);
            }
        }

        using var probeResponse = await SendAsync(
            token,
            $"{pullRequestPath}/comments?per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={(maxPages + 1).ToString(CultureInfo.InvariantCulture)}",
            cancellationToken);

        if (!probeResponse.IsSuccessStatusCode)
        {
            var unavailable = StatusUnavailable("pull request review comments", probeResponse);
            return CommentsRead.Unavailable(unavailable.Reason, unavailable.Retryable);
        }

        var beyond = await probeResponse.Content.ReadFromJsonAsync<List<ReviewCommentPayload>>(cancellationToken);
        return beyond is { Count: > 0 }
            ? CommentsRead.Unavailable(
                "GitHub returned more pull request review comments than the bounded read covers.",
                retryable: false)
            : CommentsRead.Complete(comments);
    }

    private static PullRequestReview ToDomain(ReviewPayload payload) => new(
        payload.Id,
        payload.User?.Login,
        ParseReviewState(payload.State),
        payload.CommitId ?? string.Empty,
        payload.Body,
        payload.SubmittedAt);

    private static PullRequestReviewComment ToDomain(ReviewCommentPayload payload) => new(
        payload.Id,
        payload.User?.Login,
        payload.Path,
        payload.Line,
        payload.Body ?? string.Empty,
        payload.CreatedAt);

    private static PullRequestReviewState ParseReviewState(string? state) => state switch
    {
        "APPROVED" => PullRequestReviewState.Approved,
        "CHANGES_REQUESTED" => PullRequestReviewState.ChangesRequested,
        "COMMENTED" => PullRequestReviewState.Commented,
        "DISMISSED" => PullRequestReviewState.Dismissed,
        "PENDING" => PullRequestReviewState.Pending,
        _ => PullRequestReviewState.Unknown,
    };

    private readonly record struct HeadRead(
        string? HeadSha,
        GitHubPullRequestReviewOutcome.Unavailable? Failure)
    {
        public static HeadRead Complete(string headSha) => new(headSha, null);

        public static HeadRead Unavailable(string reason, bool retryable) =>
            new(null, new GitHubPullRequestReviewOutcome.Unavailable(reason, retryable));
    }

    private sealed record ReviewsRead(
        IReadOnlyList<PullRequestReview> Reviews,
        GitHubPullRequestReviewOutcome.Unavailable? Failure)
    {
        public static ReviewsRead Complete(List<PullRequestReview> reviews) => new(reviews, null);

        public static ReviewsRead Unavailable(string reason, bool retryable) =>
            new([], new GitHubPullRequestReviewOutcome.Unavailable(reason, retryable));
    }

    private sealed record CommentsRead(
        IReadOnlyList<PullRequestReviewComment> Comments,
        GitHubPullRequestReviewOutcome.Unavailable? Failure)
    {
        public static CommentsRead Complete(List<PullRequestReviewComment> comments) => new(comments, null);

        public static CommentsRead Unavailable(string reason, bool retryable) =>
            new([], new GitHubPullRequestReviewOutcome.Unavailable(reason, retryable));
    }

    private sealed record UserPayload
    {
        [JsonPropertyName("login")]
        public string? Login { get; init; }
    }

    private sealed record ReviewPayload
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("user")]
        public UserPayload? User { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("commit_id")]
        public string? CommitId { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("submitted_at")]
        public DateTimeOffset? SubmittedAt { get; init; }
    }

    private sealed record ReviewCommentPayload
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("user")]
        public UserPayload? User { get; init; }

        [JsonPropertyName("path")]
        public string? Path { get; init; }

        [JsonPropertyName("line")]
        public int? Line { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset? CreatedAt { get; init; }
    }

    [SuppressMessage(
        "Minor Code Smell",
        "S1075:URIs should not be hardcoded",
        Justification = "The slash joins two escaped path segments under the configured API root; it is not a URL.")]
    private async Task<GitHubRepositoryObservationOutcome> ReadAsync(
        GitHubRepositoryReference repository,
        string branch,
        string token,
        CancellationToken cancellationToken)
    {
        var repositoryPath = Uri.EscapeDataString(repository.Owner) + "/" + Uri.EscapeDataString(repository.Name);

        using var branchResponse = await SendAsync(
            token,
            $"repos/{repositoryPath}/git/ref/heads/{EscapeBranch(branch)}",
            cancellationToken);

        if (branchResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "The bound branch does not exist on GitHub.",
                Retryable: false);
        }

        if (!branchResponse.IsSuccessStatusCode)
        {
            return StatusUnavailable("branch", branchResponse);
        }

        var branchRef = await branchResponse.Content.ReadFromJsonAsync<BranchRefPayload>(cancellationToken);
        if (branchRef?.Object?.Sha is not { } branchHeadSha || !IsSha(branchHeadSha))
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "GitHub returned no valid branch head SHA.",
                Retryable: false);
        }

        using var pullRequestsResponse = await SendAsync(
            token,
            $"repos/{repositoryPath}/pulls?state=open&head={Uri.EscapeDataString($"{repository.Owner}:{branch}")}&per_page=100",
            cancellationToken);

        if (!pullRequestsResponse.IsSuccessStatusCode)
        {
            return StatusUnavailable("open pull request", pullRequestsResponse);
        }

        var pullRequests = await pullRequestsResponse.Content
            .ReadFromJsonAsync<List<PullRequestPayload>>(cancellationToken);

        var pullRequest = pullRequests?.FirstOrDefault();
        if (pullRequest is null)
        {
            return new GitHubRepositoryObservationOutcome.Observed(branchHeadSha, null);
        }

        if (pullRequest.Number <= 0
            || string.IsNullOrWhiteSpace(pullRequest.HtmlUrl)
            || pullRequest.Head?.Sha is not { } pullRequestHeadSha
            || !IsSha(pullRequestHeadSha))
        {
            return new GitHubRepositoryObservationOutcome.Unavailable(
                "GitHub returned an open pull request without a valid number, URL, or head SHA.",
                Retryable: false);
        }

        var checks = await ReadCheckRunsAsync(repositoryPath, pullRequestHeadSha, token, cancellationToken);
        if (checks.Failure is { } failure)
        {
            return failure;
        }

        return new GitHubRepositoryObservationOutcome.Observed(
            branchHeadSha,
            new GitHubPullRequest(
                pullRequest.Number,
                pullRequest.HtmlUrl,
                pullRequestHeadSha,
                checks.State));
    }

    private async Task<HttpResponseMessage> SendAsync(
        string token,
        string relativePath,
        CancellationToken cancellationToken,
        string accept = JsonMediaType)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            EndpointUrl.Resolve(integration.Value.App.ApiBaseUrl, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);

        return await httpClient.SendAsync(request, cancellationToken);
    }

    private static GitHubRepositoryObservationOutcome.Unavailable StatusUnavailable(
        string subject,
        HttpResponseMessage response) =>
        new(
            $"GitHub returned status {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)} while reading the {subject}.",
            Retryable: (int)response.StatusCode >= 500 || IsRateLimited(response));

    /// <summary>
    /// GitHub reports primary rate limits as <c>403</c> with <c>x-ratelimit-remaining: 0</c> and secondary rate
    /// limits as <c>403</c> or <c>429</c> with <c>retry-after</c>. Those are transient; a bare permission
    /// <c>403</c> is not, and retrying it would only repeat the same refusal.
    /// </summary>
    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        if (response.StatusCode != System.Net.HttpStatusCode.Forbidden)
        {
            return false;
        }

        return response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
                && remaining.Any(static value => string.Equals(value.Trim(), "0", StringComparison.Ordinal))
            || response.Headers.Contains("retry-after");
    }

    /// <summary>
    /// A branch name is a sequence of path segments; each is escaped so a slash stays a separator rather than
    /// becoming part of one segment. The result is still a fixed GitHub ref path, never a caller-chosen URL.
    /// </summary>
    private static string EscapeBranch(string branch) =>
        string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// A Git object id is SHA-1 (40 characters) or SHA-256 (64), hex. Anything else is not a SHA the platform
    /// will record: a short, empty, or arbitrary value would read as an observation it is not.
    /// </summary>
    private static bool IsSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// Reads every page of check runs, up to a bound, and reduces GitHub's per-check statuses and conclusions to
    /// the one state the platform records. A failure dominates a pending check, because a run whose checks already
    /// failed is not merely still running. A total that the bounded read cannot cover is <see
    /// cref="PullRequestCheckState.Unknown"/>: an unread page could contain the failure that decides the state.
    /// </summary>
    private async Task<CheckRunsRead> ReadCheckRunsAsync(
        string repositoryPath,
        string headSha,
        string token,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maxPages = 10;
        var seen = 0;
        var totalCount = 0;
        var pending = false;
        var succeeded = false;

        for (var page = 1; page <= maxPages; page++)
        {
            using var response = await SendAsync(
                token,
                $"repos/{repositoryPath}/commits/{headSha}/check-runs?per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // A force-push between reading the PR and its checks makes the old head disappear. That is
                // transient: the next observation reads the current head rather than freezing a 404 forever.
                return CheckRunsRead.Unavailable(
                    "GitHub returned status 404 while reading the pull request checks; the head may have moved.",
                    retryable: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                var unavailable = StatusUnavailable("pull request checks", response);
                return CheckRunsRead.Unavailable(unavailable.Reason, unavailable.Retryable);
            }

            var payload = await response.Content.ReadFromJsonAsync<CheckRunsPayload>(cancellationToken);
            var checks = payload?.CheckRuns;
            if (checks is not { Count: > 0 })
            {
                return CompleteChecks(payload?.TotalCount ?? totalCount, seen, pending, succeeded);
            }

            totalCount = Math.Max(totalCount, payload!.TotalCount);
            seen += checks.Count;

            foreach (var check in checks)
            {
                if (!string.Equals(check.Status, "completed", StringComparison.Ordinal))
                {
                    pending = true;
                    continue;
                }

                if (check.Conclusion is "success" or "neutral" or "skipped")
                {
                    succeeded = true;
                    continue;
                }

                return CheckRunsRead.Observed(PullRequestCheckState.Failure);
            }

            if (seen >= totalCount || checks.Count < pageSize)
            {
                return CompleteChecks(totalCount, seen, pending, succeeded);
            }
        }

        // There are checks the bounded read did not see, so a Success verdict would be a guess.
        return CheckRunsRead.Observed(PullRequestCheckState.Unknown);
    }

    private static CheckRunsRead CompleteChecks(
        int totalCount,
        int seen,
        bool pending,
        bool succeeded)
    {
        if (totalCount > 0 && seen < totalCount)
        {
            return CheckRunsRead.Observed(PullRequestCheckState.Unknown);
        }

        if (pending)
        {
            return CheckRunsRead.Observed(PullRequestCheckState.Pending);
        }

        return succeeded
            ? CheckRunsRead.Observed(PullRequestCheckState.Success)
            : CheckRunsRead.Observed(PullRequestCheckState.Unknown);
    }

    private sealed record BranchRefPayload
    {
        [JsonPropertyName("object")]
        public BranchObjectPayload? Object { get; init; }
    }

    private sealed record BranchObjectPayload
    {
        [JsonPropertyName("sha")]
        public string? Sha { get; init; }
    }

    private sealed record PullRequestPayload
    {
        [JsonPropertyName("number")]
        public int Number { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("head")]
        public PullRequestHeadPayload? Head { get; init; }
    }

    private sealed record PullRequestHeadPayload
    {
        [JsonPropertyName("sha")]
        public string? Sha { get; init; }
    }

    /// <summary>One bounded read of a commit's check runs: a final state, or why GitHub could not be read.</summary>
    private readonly record struct CheckRunsRead(
        PullRequestCheckState State,
        GitHubRepositoryObservationOutcome.Unavailable? Failure)
    {
        public static CheckRunsRead Observed(PullRequestCheckState state) => new(state, null);

        public static CheckRunsRead Unavailable(string reason, bool retryable) =>
            new(PullRequestCheckState.Unknown, new GitHubRepositoryObservationOutcome.Unavailable(reason, retryable));
    }

    private sealed record CheckRunsPayload
    {
        [JsonPropertyName("total_count")]
        public int TotalCount { get; init; }

        [JsonPropertyName("check_runs")]
        public List<CheckRunPayload>? CheckRuns { get; init; }
    }

    private sealed record CheckRunPayload
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("conclusion")]
        public string? Conclusion { get; init; }
    }
}
