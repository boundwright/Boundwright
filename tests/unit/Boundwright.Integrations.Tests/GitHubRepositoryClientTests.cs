using System.Net;
using System.Text.Json;
using Boundwright.Contracts.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Boundwright.Integrations.Tests;

/// <summary>
/// The observation must be GitHub's answer, read with the same attempt mint a claim uses, and an unavailable read
/// must never become an empty SHA that reads as "no pull request". SPEC §11.4, §18.1, §12.3, LC-06.
/// </summary>
public sealed class GitHubRepositoryClientTests
{
    [Fact]
    public async Task An_observation_reads_the_branch_the_open_pull_request_and_its_checks()
    {
        var handler = new FakeGitHubObservationHandler();
        var broker = new RecordingBroker();
        var client = Client(handler, broker);

        var outcome = await client.ObserveAsync(
            "https://github.com/acme/repo.git",
            "feature/observe",
            CancellationToken.None);

        var observed = Assert.IsType<GitHubRepositoryObservationOutcome.Observed>(outcome);
        Assert.Equal(handler.BranchSha, observed.BranchHeadSha);
        Assert.NotNull(observed.PullRequest);
        Assert.Equal(7, observed.PullRequest.Number);
        Assert.Equal("https://github.com/acme/repo/pull/7", observed.PullRequest.Url);
        Assert.Equal(new string('b', 40), observed.PullRequest.HeadSha);
        Assert.Equal(PullRequestCheckState.Success, observed.PullRequest.CheckState);

        var repository = Assert.Single(broker.Minted);
        Assert.Equal("acme/repo", repository.FullName);

        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal("ghs_observation", request.Headers.Authorization?.Parameter));
        Assert.Contains(
            handler.Requests,
            request => request.RequestUri!.AbsolutePath.Contains("repos/acme/repo/git/ref/heads/feature/observe", StringComparison.Ordinal));
        Assert.Contains(
            handler.Requests,
            request => request.RequestUri!.Query.Contains("head=acme%3Afeature%2Fobserve", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_branch_with_no_open_pull_request_is_still_an_observation()
    {
        var handler = new FakeGitHubObservationHandler { PullRequestsJson = "[]" };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var observed = Assert.IsType<GitHubRepositoryObservationOutcome.Observed>(outcome);
        Assert.Equal(handler.BranchSha, observed.BranchHeadSha);
        Assert.Null(observed.PullRequest);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task An_unreachable_github_is_unavailable_and_never_an_empty_sha()
    {
        var handler = new FakeGitHubObservationHandler
        {
            ThrowOnSend = new HttpRequestException("connection refused"),
        };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Contains("unreachable", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ghs_", unavailable.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_disabled_integration_does_not_mint_or_touch_the_network()
    {
        var handler = new FakeGitHubObservationHandler();
        var broker = new RecordingBroker();
        var client = Client(handler, broker, enabled: false);

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Contains("not configured", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(broker.Minted);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_branch_that_does_not_exist_is_unavailable_rather_than_a_missing_pull_request()
    {
        var handler = new FakeGitHubObservationHandler { BranchStatusCode = HttpStatusCode.NotFound };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Contains("does not exist", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(unavailable.Retryable);
    }

    [Theory]
    [InlineData("""{ "total_count": 0, "check_runs": [] }""", PullRequestCheckState.Unknown)]
    [InlineData("""{ "total_count": 1, "check_runs": [{ "status": "in_progress", "conclusion": null }] }""", PullRequestCheckState.Pending)]
    [InlineData("""{ "total_count": 1, "check_runs": [{ "status": "completed", "conclusion": "failure" }] }""", PullRequestCheckState.Failure)]
    [InlineData("""{ "total_count": 2, "check_runs": [{ "status": "completed", "conclusion": "success" }, { "status": "completed", "conclusion": "skipped" }] }""", PullRequestCheckState.Success)]
    public async Task Checks_are_reduced_to_the_state_the_platform_records(string checks, PullRequestCheckState expected)
    {
        var handler = new FakeGitHubObservationHandler { CheckRunsJson = checks };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var observed = Assert.IsType<GitHubRepositoryObservationOutcome.Observed>(outcome);
        Assert.Equal(expected, observed.PullRequest?.CheckState);
    }

    [Fact]
    public async Task A_failure_on_a_later_check_runs_page_is_not_reduced_away()
    {
        var handler = new FakeGitHubObservationHandler();
        handler.CheckRunsPages[1] = JsonSerializer.Serialize(new
        {
            total_count = 101,
            check_runs = Enumerable.Repeat(new { status = "completed", conclusion = "success" }, 100),
        });
        handler.CheckRunsPages[2] =
            """{ "total_count": 101, "check_runs": [{ "status": "completed", "conclusion": "failure" }] }""";
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var observed = Assert.IsType<GitHubRepositoryObservationOutcome.Observed>(outcome);
        Assert.Equal(PullRequestCheckState.Failure, observed.PullRequest?.CheckState);
        Assert.Contains(
            handler.Requests,
            request => request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_check_total_the_bounded_read_cannot_cover_is_unknown_not_success()
    {
        var handler = new FakeGitHubObservationHandler();
        handler.CheckRunsPages[1] = JsonSerializer.Serialize(new
        {
            total_count = 200,
            check_runs = Enumerable.Repeat(new { status = "completed", conclusion = "success" }, 100),
        });
        handler.CheckRunsPages[2] = """{ "total_count": 200, "check_runs": [] }""";
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var observed = Assert.IsType<GitHubRepositoryObservationOutcome.Observed>(outcome);
        Assert.Equal(PullRequestCheckState.Unknown, observed.PullRequest?.CheckState);
    }

    [Fact]
    public async Task A_check_runs_404_during_a_force_push_is_retryable()
    {
        var handler = new FakeGitHubObservationHandler { ChecksStatusCode = HttpStatusCode.NotFound };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.True(unavailable.Retryable);
        Assert.Contains("checks", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task A_failed_pull_request_read_carries_its_retryable_verdict(
        HttpStatusCode status,
        bool retryable)
    {
        var handler = new FakeGitHubObservationHandler { PullRequestsStatusCode = status };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Equal(retryable, unavailable.Retryable);
        Assert.DoesNotContain("ghs_", unavailable.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x-ratelimit-remaining", "0")]
    [InlineData("retry-after", "60")]
    public async Task A_forbidden_rate_limit_is_retryable(string header, string value)
    {
        var handler = new FakeGitHubObservationHandler { PullRequestsStatusCode = HttpStatusCode.Forbidden };
        handler.ResponseHeaders[header] = value;
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.True(unavailable.Retryable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggg")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task A_branch_head_that_is_not_a_sha_is_unavailable_rather_than_recorded(string sha)
    {
        var handler = new FakeGitHubObservationHandler { BranchSha = sha };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ObserveAsync("https://github.com/acme/repo", "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Contains("valid branch head", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(unavailable.Retryable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://github.com/acme/repo")]
    [InlineData("https://github.com/acme")]
    [InlineData("https://github.com/acme/repo/tree/main")]
    [InlineData("https://github.com/acme/repo?tab=readme")]
    public async Task A_repository_that_is_not_a_canonical_github_reference_is_unavailable_without_minting(
        string? repositoryUrl)
    {
        var handler = new FakeGitHubObservationHandler();
        var broker = new RecordingBroker();
        var client = Client(handler, broker);

        var outcome = await client.ObserveAsync(repositoryUrl, "main", CancellationToken.None);

        var unavailable = Assert.IsType<GitHubRepositoryObservationOutcome.Unavailable>(outcome);
        Assert.Contains("repository URL", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(unavailable.Retryable);
        Assert.Empty(broker.Minted);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_review_context_reads_the_diff_reviews_and_review_comments()
    {
        var handler = new FakeGitHubObservationHandler();
        var broker = new RecordingBroker();
        var client = Client(handler, broker);

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo.git",
            pullRequestNumber: 7,
            CancellationToken.None);

        var observed = Assert.IsType<GitHubPullRequestReviewOutcome.Observed>(outcome);
        Assert.Equal("diff --git a/a.cs b/a.cs", observed.Context.Diff);
        Assert.Equal(7, observed.Context.PullRequestNumber);
        Assert.Equal(new string('b', 40), observed.Context.HeadSha);

        var review = Assert.Single(observed.Context.Reviews);
        Assert.Equal(PullRequestReviewState.Approved, review.State);
        Assert.Equal(new string('b', 40), review.CommitId);
        Assert.Equal("Looks good", review.Body);

        var comment = Assert.Single(observed.Context.Comments);
        Assert.Equal("src/Parser.cs", comment.Path);
        Assert.Equal(12, comment.Line);
        Assert.Equal("Nit", comment.Body);

        Assert.Equal("acme/repo", Assert.Single(broker.Minted).FullName);
        Assert.Contains(
            handler.Requests,
            request => request.Headers.Accept.Any(value => value.MediaType == "application/vnd.github.v3.diff"));
    }

    [Fact]
    public async Task A_review_read_exactly_at_the_bound_is_complete()
    {
        var handler = new FakeGitHubObservationHandler();
        for (var page = 1; page <= 10; page++)
        {
            handler.ReviewPages[page] = ReviewPage(count: 100, firstId: page * 100);
        }

        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var observed = Assert.IsType<GitHubPullRequestReviewOutcome.Observed>(outcome);
        Assert.Equal(1_000, observed.Context.Reviews.Count);
        Assert.Contains(handler.Requests, request => request.RequestUri!.Query.Contains("page=11", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_review_read_past_the_bound_is_unavailable_without_retry()
    {
        var handler = new FakeGitHubObservationHandler();
        for (var page = 1; page <= 10; page++)
        {
            handler.ReviewPages[page] = ReviewPage(count: 100, firstId: page * 100);
        }

        handler.ReviewPages[11] = ReviewPage(count: 1, firstId: 1_001);
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var unavailable = Assert.IsType<GitHubPullRequestReviewOutcome.Unavailable>(outcome);
        Assert.False(unavailable.Retryable);
        Assert.Contains("more pull request reviews", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_review_comment_read_past_the_bound_is_unavailable_without_retry()
    {
        var handler = new FakeGitHubObservationHandler();
        for (var page = 1; page <= 10; page++)
        {
            handler.ReviewCommentPages[page] = ReviewCommentPage(count: 100, firstId: page * 100);
        }

        handler.ReviewCommentPages[11] = ReviewCommentPage(count: 1, firstId: 1_001);
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var unavailable = Assert.IsType<GitHubPullRequestReviewOutcome.Unavailable>(outcome);
        Assert.False(unavailable.Retryable);
        Assert.Contains("review comments", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_pull_request_head_that_moves_while_reading_is_unavailable()
    {
        const string other = "cccccccccccccccccccccccccccccccccccccccc";
        var handler = new FakeGitHubObservationHandler();
        handler.PullRequestResponses.Enqueue(
            """{ "number": 7, "head": { "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" } }""");
        handler.PullRequestResponses.Enqueue(
            $$"""{ "number": 7, "head": { "sha": "{{other}}" } }""");
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var unavailable = Assert.IsType<GitHubPullRequestReviewOutcome.Unavailable>(outcome);
        Assert.True(unavailable.Retryable);
        Assert.Contains("head moved", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_failed_review_comment_read_is_unavailable_rather_than_an_empty_comment_list()
    {
        var handler = new FakeGitHubObservationHandler
        {
            ReviewCommentsStatusCode = HttpStatusCode.Forbidden,
        };
        var client = Client(handler, new RecordingBroker());

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var unavailable = Assert.IsType<GitHubPullRequestReviewOutcome.Unavailable>(outcome);
        Assert.Contains("review comments", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(unavailable.Retryable);
    }

    [Fact]
    public async Task A_disabled_integration_does_not_read_review_context()
    {
        var handler = new FakeGitHubObservationHandler();
        var broker = new RecordingBroker();
        var client = Client(handler, broker, enabled: false);

        var outcome = await client.ReadReviewContextAsync(
            "https://github.com/acme/repo",
            pullRequestNumber: 7,
            CancellationToken.None);

        var unavailable = Assert.IsType<GitHubPullRequestReviewOutcome.Unavailable>(outcome);
        Assert.False(unavailable.Retryable);
        Assert.Empty(broker.Minted);
        Assert.Empty(handler.Requests);
    }

    private static string ReviewPage(int count, long firstId) =>
        "[" + string.Join(
            ",",
            Enumerable.Range(0, count).Select(index =>
                $$"""{"id":{{firstId + index}},"user":{"login":"octocat"},"state":"APPROVED","commit_id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","body":null,"submitted_at":"2026-12-01T00:00:00Z"}""")) + "]";

    private static string ReviewCommentPage(int count, long firstId) =>
        "[" + string.Join(
            ",",
            Enumerable.Range(0, count).Select(index =>
                $$"""{"id":{{firstId + index}},"user":{"login":"octocat"},"path":"src/Parser.cs","line":12,"body":"Nit","created_at":"2026-12-01T00:01:00Z"}""")) + "]";

    private static GitHubRepositoryClient Client(
        FakeGitHubObservationHandler handler,
        IGitHubTokenBroker broker,
        bool enabled = true) =>
        new(
            broker,
            Options.Create(new GitHubIntegrationOptions
            {
                Enabled = enabled,
                App = TestHttp.Options(),
            }),
            new HttpClient(handler),
            NullLogger<GitHubRepositoryClient>.Instance);

    /// <summary>
    /// A broker that records the repository it was asked to mint for and returns a credential shape. The observer
    /// must reach the same attempt mint as a claim, so this is the seam the test watches.
    /// </summary>
    private sealed class RecordingBroker : IGitHubTokenBroker
    {
        public List<GitHubRepositoryReference> Minted { get; } = [];

        public Task<InstallationToken> MintAttemptTokenAsync(
            GitHubRepositoryReference repository,
            CancellationToken cancellationToken)
        {
            Minted.Add(repository);
            return Task.FromResult(Token(repository));
        }

        public Task<InstallationToken> MintAsync(
            IReadOnlyCollection<string> repositories,
            IReadOnlyCollection<GitHubPermission>? permissions,
            CancellationToken cancellationToken) =>
            Task.FromResult(Token());

        public Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult<InstallationTokenRevocation>(new InstallationTokenRevocation.Revoked());

        private static InstallationToken Token(GitHubRepositoryReference? repository = null) => new()
        {
            Token = "ghs_observation",
            ExpiresAt = DateTimeOffset.UnixEpoch.AddHours(1),
            RepositoryNames = repository is null ? ["repo"] : [repository.Name],
            Permissions = GitHubTokenBroker.AttemptPermissions,
        };
    }
}
