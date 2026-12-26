using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeFleet.Contracts.GitHub;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Integrations;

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

        using var checksResponse = await SendAsync(
            token,
            $"repos/{repositoryPath}/commits/{pullRequestHeadSha}/check-runs?per_page=100",
            cancellationToken);

        if (!checksResponse.IsSuccessStatusCode)
        {
            return StatusUnavailable("pull request checks", checksResponse);
        }

        var checks = await checksResponse.Content.ReadFromJsonAsync<CheckRunsPayload>(cancellationToken);
        var checkState = CheckStateOf(checks);

        return new GitHubRepositoryObservationOutcome.Observed(
            branchHeadSha,
            new GitHubPullRequest(
                pullRequest.Number,
                pullRequest.HtmlUrl,
                pullRequestHeadSha,
                checkState));
    }

    private async Task<HttpResponseMessage> SendAsync(
        string token,
        string relativePath,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            EndpointUrl.Resolve(integration.Value.App.ApiBaseUrl, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);

        return await httpClient.SendAsync(request, cancellationToken);
    }

    private static GitHubRepositoryObservationOutcome.Unavailable StatusUnavailable(
        string subject,
        HttpResponseMessage response) =>
        new(
            $"GitHub returned status {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)} while reading the {subject}.",
            Retryable: (int)response.StatusCode >= 500 || (int)response.StatusCode == 429);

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
    /// Reduces GitHub's per-check statuses and conclusions to the one state the platform records. A failure
    /// dominates a pending check, because a run whose checks already failed is not merely still running.
    /// </summary>
    private static PullRequestCheckState CheckStateOf(CheckRunsPayload? payload)
    {
        if (payload?.TotalCount is not > 0 || payload.CheckRuns is not { Count: > 0 })
        {
            return PullRequestCheckState.Unknown;
        }

        var pending = false;
        var succeeded = false;

        foreach (var check in payload.CheckRuns)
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

            return PullRequestCheckState.Failure;
        }

        if (pending)
        {
            return PullRequestCheckState.Pending;
        }

        return succeeded ? PullRequestCheckState.Success : PullRequestCheckState.Unknown;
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
