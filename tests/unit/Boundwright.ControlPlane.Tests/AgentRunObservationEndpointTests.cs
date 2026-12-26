using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.RunObservations;
using Boundwright.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The inspection body must expose the observed pull request and head SHA, and must distinguish an unavailable
/// observation from a branch with no pull request. SPEC §11.4, §12.3, LC-06.
/// </summary>
public sealed class AgentRunObservationEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long RunId = 42;
    private readonly ScriptedGitHubRepositoryClient _github = new();
    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _factory = new ControlPlaneFactory(fixture.ConnectionString, gitHubRepository: _github);
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Inspection_exposes_the_observed_pull_request_link_head_sha_and_check_state()
    {
        _factory.SeedRun(RunId, AgentRunState.Finished);
        var branchSha = new string('a', 40);
        var pullRequestSha = new string('b', 40);
        _github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            branchSha,
            new GitHubPullRequest(
                7,
                "https://github.com/acme/repo/pull/7",
                pullRequestSha,
                PullRequestCheckState.Success)));

        await ObserveAsync();

        var response = await _client.GetAsync($"/v1/agent-runs/{RunId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Null(body["pullRequestObservationUnavailableReason"]);

        var observed = body["observedPullRequest"];
        Assert.NotNull(observed);
        Assert.Equal(branchSha, observed["branchHeadSha"]!.GetValue<string>());
        Assert.Equal(7, observed["number"]!.GetValue<int>());
        Assert.Equal("https://github.com/acme/repo/pull/7", observed["url"]!.GetValue<string>());
        Assert.Equal(pullRequestSha, observed["headSha"]!.GetValue<string>());
        Assert.Equal("Success", observed["checkState"]!.GetValue<string>());
    }

    [Fact]
    public async Task Inspection_reports_an_absent_observation_with_its_reason_not_an_empty_sha()
    {
        _factory.SeedRun(RunId, AgentRunState.Finished);
        _github.Enqueue(new GitHubRepositoryObservationOutcome.Unavailable(
            "GitHub was unreachable while the branch was being observed."));

        await ObserveAsync();

        var response = await _client.GetAsync($"/v1/agent-runs/{RunId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Null(body["observedPullRequest"]);
        Assert.Equal(
            "GitHub was unreachable while the branch was being observed.",
            body["pullRequestObservationUnavailableReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Another_project_cannot_read_the_observation()
    {
        _factory.SeedRun(RunId, AgentRunState.Finished);
        _github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(new string('a', 40), null));
        await ObserveAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var otherProject = new ProjectRecord
        {
            OwnerActorId = "observation-other",
            DisplayName = "Other project",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Projects.Add(otherProject);
        await db.SaveChangesAsync();

        using var otherFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "observation-other",
            scoping: ProjectScopingOptions.For(otherProject.ProjectId, "observation-other"),
            gitHubRepository: new ScriptedGitHubRepositoryClient());
        using var otherClient = otherFactory.CreateClient();

        var response = await otherClient.GetAsync($"/v1/agent-runs/{RunId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task ObserveAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRunObservationStore>();
        await store.ObserveAsync(RunId, DateTimeOffset.UtcNow, CancellationToken.None);
    }
}
