using System.Globalization;
using Boundwright.Contracts.Events;
using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.RunObservations;
using Boundwright.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// Exercises the observation against real PostgreSQL, because the guarantees are the row keyed by run and the
/// locked replacement of an earlier observation. The GitHub read is scripted, so a force-push is the second answer
/// rather than a network fixture. SPEC §11.4, §12.3, LC-06, §20.1.
/// </summary>
public sealed class PostgresRunObservationStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
        // Every seeded run executes its own revision, because a run is unique per task revision.
        await TestTasks.SeedAsync(db, _projectId, revisions: 7);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task An_observation_records_what_GitHub_answered_not_what_the_adapter_reported()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 1);

        // The adapter's claim is already in the event log, marked self-reported. The observer must not read it:
        // only GitHub's answer is an observation. SPEC §11.4.
        db.AgentEvents.Add(new AgentEventRecord
        {
            RunId = 1,
            Sequence = 2,
            Type = AgentEventNames.RunFinished,
            Source = AgentEventSource.SelfReported,
            OccurredAt = Now,
            PayloadJson = """{ "branchHeadSha": "ffffffffffffffffffffffffffffffffffffffff", "pullRequestNumber": 99 }""",
        });
        await db.SaveChangesAsync();

        var expectedSha = new string('a', 40);
        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            expectedSha,
            new GitHubPullRequest(7, "https://github.com/acme/repo/pull/7", new string('b', 40), PullRequestCheckState.Pending)));
        var store = Store(db, github);

        Assert.True(await store.ObserveAsync(1, Now, CancellationToken.None));

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 1);
        Assert.Equal(expectedSha, row.BranchHeadSha);
        Assert.Equal(7, row.PullRequestNumber);
        Assert.Equal(new string('b', 40), row.PullRequestHeadSha);
        Assert.Equal(PullRequestCheckState.Pending, row.CheckState);
        Assert.Null(row.UnavailableReason);

        var eventRow = await db.AgentEvents.SingleAsync(e => e.RunId == 1 && e.Type == AgentEventNames.RunFinished);
        Assert.Equal(AgentEventSource.SelfReported, eventRow.Source);
        Assert.Contains("ffffffff", eventRow.PayloadJson, StringComparison.Ordinal);

        var state = await store.FindAsync(1, _projectId, CancellationToken.None);
        Assert.NotNull(state?.Observation);
        Assert.Equal(expectedSha, state.Observation.BranchHeadSha);
        Assert.Equal("https://github.com/acme/repo/pull/7", state.Observation.PullRequestUrl);
        Assert.Equal(new string('b', 40), state.Observation.PullRequestHeadSha);
    }

    [Fact]
    public async Task A_force_push_replaces_the_recorded_head_sha()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 2);

        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            new string('1', 40),
            new GitHubPullRequest(7, "https://github.com/acme/repo/pull/7", new string('1', 40), PullRequestCheckState.Success)));
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            new string('2', 40),
            new GitHubPullRequest(7, "https://github.com/acme/repo/pull/7", new string('2', 40), PullRequestCheckState.Failure)));
        var store = Store(db, github);

        Assert.True(await store.ObserveAsync(2, Now, CancellationToken.None));
        Assert.True(await store.ObserveAsync(2, Now.AddMinutes(1), CancellationToken.None));

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 2);
        Assert.Equal(new string('2', 40), row.BranchHeadSha);
        Assert.Equal(new string('2', 40), row.PullRequestHeadSha);
        Assert.Equal(PullRequestCheckState.Failure, row.CheckState);
        Assert.Equal(Now.AddMinutes(1), row.ObservedAt);
        Assert.DoesNotContain(new string('1', 40), await AllShasAsync(db, 2), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitHub_unreachable_leaves_the_run_finished_and_the_observation_absent_with_a_reason()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 3);

        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Unavailable("GitHub was unreachable while the branch was being observed."));
        var store = Store(db, github);

        Assert.True(await store.ObserveAsync(3, Now, CancellationToken.None));

        var run = await db.AgentRuns.SingleAsync(r => r.RunId == 3);
        Assert.Equal(AgentRunState.Finished, run.State);

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 3);
        Assert.Null(row.BranchHeadSha);
        Assert.Null(row.PullRequestHeadSha);
        Assert.Null(row.ObservedAt);
        Assert.Equal("GitHub was unreachable while the branch was being observed.", row.UnavailableReason);
        Assert.Equal(Now.AddMinutes(1), row.NextAttemptAt);

        var state = await store.FindAsync(3, _projectId, CancellationToken.None);
        Assert.Null(state?.Observation);
        Assert.Equal("GitHub was unreachable while the branch was being observed.", state?.UnavailableReason);
    }

    [Fact]
    public async Task A_successful_row_is_re_observed_when_refresh_is_due_so_a_force_push_can_win()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 4);

        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            new string('c', 40),
            new GitHubPullRequest(7, "https://github.com/acme/repo/pull/7", new string('c', 40), PullRequestCheckState.Pending)));
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(
            new string('d', 40),
            new GitHubPullRequest(7, "https://github.com/acme/repo/pull/7", new string('d', 40), PullRequestCheckState.Failure)));
        var store = Store(db, github);

        Assert.Equal(1, await store.ObservePendingAsync(Now, maxRuns: 10, CancellationToken.None));
        Assert.Equal(0, await store.ObservePendingAsync(Now.AddMinutes(4), maxRuns: 10, CancellationToken.None));
        Assert.Equal(1, await store.ObservePendingAsync(Now.AddMinutes(6), maxRuns: 10, CancellationToken.None));

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 4);
        Assert.Equal(new string('d', 40), row.BranchHeadSha);
        Assert.Equal(PullRequestCheckState.Failure, row.CheckState);
        Assert.Equal(Now.AddMinutes(6), row.ObservedAt);
        Assert.Equal(2, github.Calls.Count);
    }

    [Fact]
    public async Task An_unfinished_run_is_not_observed()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var run = new AgentRun
        {
            RunId = 7,
            ProjectId = _projectId,
            TaskId = 1,
            RequirementsRevision = 7,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = "attempt-7",
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };
        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);
        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();

        var github = new ScriptedGitHubRepositoryClient();
        var store = Store(db, github);

        Assert.False(await store.ObserveAsync(7, Now, CancellationToken.None));
        Assert.Equal(0, await store.ObservePendingAsync(Now, maxRuns: 10, CancellationToken.None));
        Assert.Empty(github.Calls);
        Assert.Empty(db.RunPullRequests);
    }

    [Fact]
    public async Task A_failed_observation_is_retried_when_its_bound_passes()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 5);

        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Unavailable("GitHub was unreachable."));
        github.Enqueue(new GitHubRepositoryObservationOutcome.Observed(new string('d', 40), null));
        var store = Store(db, github);

        Assert.Equal(1, await store.ObservePendingAsync(Now, maxRuns: 10, CancellationToken.None));
        Assert.Equal(0, await store.ObservePendingAsync(Now.AddSeconds(30), maxRuns: 10, CancellationToken.None));
        Assert.Equal(1, await store.ObservePendingAsync(Now.AddMinutes(2), maxRuns: 10, CancellationToken.None));

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 5);
        Assert.Equal(new string('d', 40), row.BranchHeadSha);
        Assert.Null(row.UnavailableReason);
    }

    [Fact]
    public async Task A_permanent_failure_is_recorded_but_is_not_retried()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedFinishedRunAsync(db, runId: 6);

        var github = new ScriptedGitHubRepositoryClient();
        github.Enqueue(new GitHubRepositoryObservationOutcome.Unavailable(
            "The bound branch does not exist on GitHub.",
            Retryable: false));
        var store = Store(db, github);

        Assert.Equal(1, await store.ObservePendingAsync(Now, maxRuns: 10, CancellationToken.None));
        Assert.Equal(0, await store.ObservePendingAsync(Now.AddHours(1), maxRuns: 10, CancellationToken.None));
        Assert.Single(github.Calls);

        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == 6);
        Assert.Equal("The bound branch does not exist on GitHub.", row.UnavailableReason);
        Assert.Null(row.NextAttemptAt);
    }

    private static PostgresRunObservationStore Store(
        ControlPlaneDbContext db,
        IGitHubRepositoryClient github,
        TimeSpan? refreshInterval = null) =>
        new(
            db,
            github,
            new RunObservationOptions
            {
                RetryInterval = TimeSpan.FromMinutes(1),
                RefreshInterval = refreshInterval ?? TimeSpan.FromMinutes(5),
            },
            NullLogger<PostgresRunObservationStore>.Instance);

    private static async Task SeedFinishedRunAsync(ControlPlaneDbContext db, long runId)
    {
        var run = new AgentRun
        {
            RunId = runId,
            ProjectId = _projectId,
            TaskId = 1,
            RequirementsRevision = runId,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };
        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();
    }

    private static async Task<string> AllShasAsync(ControlPlaneDbContext db, long runId)
    {
        var row = await db.RunPullRequests.SingleAsync(o => o.RunId == runId);
        return $"{row.BranchHeadSha}|{row.PullRequestHeadSha}";
    }
}
