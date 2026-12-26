using System.Net;
using ForgeFleet.Contracts.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Integrations.Tests;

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
