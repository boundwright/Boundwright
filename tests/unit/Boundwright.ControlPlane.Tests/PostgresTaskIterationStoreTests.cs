using Boundwright.Contracts.Events;
using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Iterations;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.RunObservations;
using Boundwright.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewVerdict = Boundwright.Contracts.Tasks.ReviewVerdict;
using TaskIterationOutcome = Boundwright.Contracts.Tasks.TaskIterationOutcome;
using TaskState = Boundwright.Contracts.Tasks.TaskState;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The dev↔review loop against real PostgreSQL: a durable round, a reviewer started at the observed SHA, a
/// verdict bound to that SHA, another developer round when it is not approved, a cap that starts nothing, and a
/// unique index that makes two instances unable to mint two runs for one round. SPEC §5 step 9, §11.1, ADR-0049.
/// </summary>
public sealed class PostgresTaskIterationStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Diff = "diff --git a/src/Parser.cs b/src/Parser.cs";
    private const int PullRequestNumber = 7;
    private long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_finished_developer_run_starts_a_reviewer_at_the_observed_head_sha()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(Diff));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var reviewer = await db.AgentRuns.SingleAsync(r => r.IterationRole == IterationRole.Reviewer);
        Assert.Equal(LoopAgentIds.Reviewer, reviewer.AgentId);
        Assert.Equal(1, reviewer.Round);
        Assert.Equal(seed.TaskId, reviewer.TaskId);
        Assert.Equal(seed.RequirementsRevision, reviewer.RequirementsRevision);
        Assert.Contains($"#{PullRequestNumber}", reviewer.Instruction, StringComparison.Ordinal);
        Assert.Contains(Head, reviewer.Instruction, StringComparison.Ordinal);
        Assert.Contains(Diff, reviewer.Instruction, StringComparison.Ordinal);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(reviewer.RunId, iteration.ReviewerRunId);
        Assert.Equal(PullRequestNumber, iteration.PullRequestNumber);
        Assert.Equal(Head, iteration.ReviewTargetSha);
        Assert.Null(iteration.Verdict);
        Assert.Null(iteration.Outcome);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var stateEvents = await db.AgentEvents
            .Where(e => e.RunId == seed.DevRunId && e.Type == AgentEventNames.TaskStateChanged)
            .OrderBy(e => e.Sequence)
            .ToListAsync();
        Assert.Equal(2, stateEvents.Count);
        Assert.Contains("\"to\":\"Running\"", stateEvents[0].PayloadJson, StringComparison.Ordinal);
        Assert.Contains("\"to\":\"Review\"", stateEvents[1].PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_resumes_the_same_round_and_an_approved_current_sha_finishes_the_task()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);

        await using (var first = await fixture.CreateDbContextAsync())
        {
            var github = new ScriptedGitHubRepositoryClient();
            github.EnqueueReview(ObservedReview(Diff));
            await Store(first, Observation(ReviewCheck.Success), github)
                .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);
        }

        long reviewerRunId;
        await using (var between = await fixture.CreateDbContextAsync())
        {
            reviewerRunId = await between.AgentRuns
                .Where(r => r.IterationRole == IterationRole.Reviewer)
                .Select(r => r.RunId)
                .SingleAsync();
            await FinishRunAsync(between, reviewerRunId);
        }

        await using (var restarted = await fixture.CreateDbContextAsync())
        {
            var github = new ScriptedGitHubRepositoryClient();
            github.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));
            var changed = await Store(restarted, Observation(ReviewCheck.Success), github)
                .ReconcileAsync(Now.AddMinutes(1), maxIterations: 10, CancellationToken.None);

            Assert.Equal(1, changed);
        }

        await using var verify = await fixture.CreateDbContextAsync();
        var task = await verify.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Done, task.State);

        var iteration = await verify.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(ReviewVerdict.Approved, iteration.Verdict);
        Assert.Null(iteration.Outcome);
        Assert.Equal(reviewerRunId, iteration.ReviewerRunId);

        var stateEvent = await verify.AgentEvents.SingleAsync(e =>
            e.RunId == reviewerRunId && e.Type == AgentEventNames.TaskStateChanged);
        Assert.Contains("\"to\":\"Done\"", stateEvent.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changes_requested_verdict_starts_the_next_developer_round_with_the_review_comments()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.ChangesRequested,
            reviewBody: "Split the parser.",
            comment: "This branch is unreachable."));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Ready, task.State);

        var first = await db.TaskIterations.SingleAsync(i =>
            i.TaskId == seed.TaskId && i.Round == 1);
        Assert.Equal(ReviewVerdict.ChangesRequested, first.Verdict);
        Assert.Null(first.Outcome);

        var second = await db.TaskIterations.SingleAsync(i =>
            i.TaskId == seed.TaskId && i.Round == 2);
        Assert.Null(second.ReviewerRunId);
        Assert.Null(second.PullRequestNumber);

        var nextDeveloper = await db.AgentRuns.SingleAsync(r => r.RunId == second.DevRunId);
        Assert.Equal(IterationRole.Developer, nextDeveloper.IterationRole);
        Assert.Equal(2, nextDeveloper.Round);
        Assert.Equal(LoopAgentIds.Developer, nextDeveloper.AgentId);
        Assert.Contains("Split the parser.", nextDeveloper.Instruction, StringComparison.Ordinal);
        Assert.Contains("This branch is unreachable.", nextDeveloper.Instruction, StringComparison.Ordinal);
        Assert.Contains($"#{PullRequestNumber}", nextDeveloper.Instruction, StringComparison.Ordinal);
        Assert.Contains(Head, nextDeveloper.Instruction, StringComparison.Ordinal);

        Assert.Equal(1, await db.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.Round == 2 && r.IterationRole == IterationRole.Developer));
    }

    [Fact]
    public async Task Exceeding_the_round_cap_leaves_the_task_in_review_and_creates_no_run()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.ChangesRequested,
            comment: "Still wrong."));

        var changed = await Store(db, Observation(ReviewCheck.Success), github, maxRounds: 1)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(ReviewVerdict.ChangesRequested, iteration.Verdict);
        Assert.Equal(TaskIterationOutcome.RoundCapReached, iteration.Outcome);

        Assert.Equal(0, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.Round == 2));
        Assert.Equal(1, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Developer));

        var capped = await db.AgentEvents.SingleAsync(e =>
            e.RunId == seed.ReviewerRunId && e.Type == AgentEventNames.TaskIterationCapped);
        Assert.Contains("\"maxRounds\":1", capped.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_force_push_after_the_reviewer_finishes_stops_the_round_as_stale()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.Approved,
            commitSha: new string('b', 40)));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.StaleReview, iteration.Outcome);
        Assert.Null(iteration.Verdict);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.Round == 2));
        Assert.Equal(1, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Reviewer));
    }

    [Fact]
    public async Task An_approval_submitted_before_the_reviewer_run_is_ignored()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.Approved,
            submittedAt: Now.AddMinutes(-1)));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(0, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Null(iteration.Verdict);
        Assert.Null(iteration.Outcome);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.Round == 2));
    }

    [Fact]
    public async Task A_reviewer_is_not_started_when_github_head_moved_past_the_observation()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(Diff, contextHeadSha: new string('b', 40)));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(0, changed);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Reviewer));

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Ready, task.State);
    }

    [Fact]
    public async Task A_verdict_is_not_read_when_github_head_moved_past_the_observation()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.Approved,
            contextHeadSha: new string('b', 40)));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(0, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Null(iteration.Verdict);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.Round == 2));
    }

    [Fact]
    public async Task A_permanent_review_read_failure_stops_the_round()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(new GitHubPullRequestReviewOutcome.Unavailable(
            "GitHub will not grant pull-request read access.",
            Retryable: false));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.ReviewUnavailable, iteration.Outcome);
        Assert.Null(iteration.Verdict);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r => r.TaskId == seed.TaskId && r.Round == 2));
    }

    [Fact]
    public async Task A_permanent_review_read_failure_on_the_first_round_moves_the_task_to_review()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(new GitHubPullRequestReviewOutcome.Unavailable(
            "GitHub will not grant pull-request read access.",
            Retryable: false));

        var changed = await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.ReviewUnavailable, iteration.Outcome);
        Assert.Null(iteration.Verdict);
        Assert.Equal(0, await db.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Reviewer));
    }

    [Fact]
    public async Task An_old_requirements_revision_is_stopped_before_it_can_finish_the_task()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using (var db = await fixture.CreateDbContextAsync())
        {
            db.TaskRevisions.Add(new TaskRevisionRecord
            {
                TaskId = seed.TaskId,
                RequirementsRevision = seed.RequirementsRevision + 1,
                Instruction = "Use the new requirements.",
                RepositoryUrl = TestTasks.RepositoryUrl,
                Branch = TestTasks.Branch,
                CreatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        await using var verify = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));

        var changed = await Store(verify, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(0, changed);

        var task = await verify.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Review, task.State);

        var iteration = await verify.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.Superseded, iteration.Outcome);
        Assert.Null(iteration.Verdict);
        Assert.Equal(0, await verify.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.Round == 2));
    }

    [Fact]
    public async Task Two_instances_cannot_start_two_reviewers_for_one_round()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        var observations = Observation(ReviewCheck.Success);

        await using var first = await fixture.CreateDbContextAsync();
        await using var second = await fixture.CreateDbContextAsync();
        var firstGitHub = new ScriptedGitHubRepositoryClient();
        firstGitHub.EnqueueReview(ObservedReview(Diff));
        var secondGitHub = new ScriptedGitHubRepositoryClient();
        secondGitHub.EnqueueReview(ObservedReview(Diff));

        await Task.WhenAll(
            Store(first, observations, firstGitHub).ReconcileAsync(Now, 10, CancellationToken.None),
            Store(second, observations, secondGitHub).ReconcileAsync(Now, 10, CancellationToken.None));

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Equal(1, await verify.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Reviewer));
        Assert.Equal(1, await verify.TaskIterations.CountAsync(i => i.TaskId == seed.TaskId));
    }

    [Fact]
    public async Task Two_instances_cannot_start_two_developer_runs_for_the_next_round()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        var observations = Observation(ReviewCheck.Success);

        await using var first = await fixture.CreateDbContextAsync();
        await using var second = await fixture.CreateDbContextAsync();
        var firstGitHub = new ScriptedGitHubRepositoryClient();
        firstGitHub.EnqueueReview(ObservedReview(Diff, ReviewState.ChangesRequested, comment: "Rework."));
        var secondGitHub = new ScriptedGitHubRepositoryClient();
        secondGitHub.EnqueueReview(ObservedReview(Diff, ReviewState.ChangesRequested, comment: "Rework."));

        await Task.WhenAll(
            Store(first, observations, firstGitHub).ReconcileAsync(Now, 10, CancellationToken.None),
            Store(second, observations, secondGitHub).ReconcileAsync(Now, 10, CancellationToken.None));

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Equal(1, await verify.TaskIterations.CountAsync(i =>
            i.TaskId == seed.TaskId && i.Round == 2));
        Assert.Equal(1, await verify.AgentRuns.CountAsync(r =>
            r.TaskId == seed.TaskId && r.Round == 2 && r.IterationRole == IterationRole.Developer));

        var task = await verify.Tasks.SingleAsync(t => t.TaskId == seed.TaskId);
        Assert.Equal(TaskState.Ready, task.State);
    }

    [Fact]
    public async Task The_database_refuses_a_second_iteration_row_and_a_second_run_for_one_round()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using var db = await fixture.CreateDbContextAsync();

        db.TaskIterations.Add(new TaskIterationRecord
        {
            TaskId = seed.TaskId,
            RequirementsRevision = seed.RequirementsRevision,
            Round = 1,
            DevRunId = seed.DevRunId,
            CreatedAt = Now,
            UpdatedAt = Now,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        var duplicate = NewRun(seed.TaskId, seed.RequirementsRevision, round: 1, IterationRole.Developer, finish: true);
        db.AgentRuns.Add(AgentRunRecord.FromDomain(duplicate));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task A_finished_run_without_a_round_is_recorded_as_round_one_instead_of_being_lost()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var taskId = await TestTasks.SeedAsync(db, _projectId);
        await db.Tasks
            .Where(t => t.TaskId == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.State, TaskState.Ready));

        var devRun = NewRun(taskId, Boundwright.Contracts.Tasks.TaskRevision.FirstRevision, round: null, role: null, finish: true);
        var devRecord = AgentRunRecord.FromDomain(devRun);
        db.AgentRuns.Add(devRecord);
        await db.SaveChangesAsync();

        var changelessObservation = new FixedRunObservationStore(null);
        var changed = await Store(db, changelessObservation, new ScriptedGitHubRepositoryClient())
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(1, changed);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == taskId);
        Assert.Equal(1, iteration.Round);
        Assert.Equal(devRecord.RunId, iteration.DevRunId);

        var storedRun = await db.AgentRuns.SingleAsync(r => r.RunId == devRecord.RunId);
        Assert.Equal(1, storedRun.Round);
        Assert.Equal(IterationRole.Developer, storedRun.IterationRole);
    }

    [Fact]
    public async Task Consensus_writes_one_notification_naming_the_repository_pull_request_sha_and_task()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using (var origin = await fixture.CreateDbContextAsync())
        {
            await SeedTelegramOriginAsync(origin, seed.TaskId);
        }

        await ApproveAsync(seed);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Equal(TaskState.Done, (await verify.Tasks.SingleAsync(t => t.TaskId == seed.TaskId)).State);

        var notification = await verify.TelegramNotifications.SingleAsync();
        Assert.Equal(seed.TaskId, notification.TaskId);
        Assert.Equal(seed.RequirementsRevision, notification.RequirementsRevision);
        Assert.Equal(1, notification.Round);
        Assert.Equal(123456, notification.BotId);
        Assert.Equal(-100, notification.ChatId);
        Assert.Equal(PullRequestNumber, notification.PullRequestNumber);
        Assert.Equal(Head, notification.HeadSha);
        Assert.Equal(nameof(TelegramNotificationState.Pending), notification.State);
        Assert.Equal(0, notification.Attempts);
        Assert.Null(notification.SentAt);
        Assert.Contains($"Task {seed.TaskId}", notification.Message, StringComparison.Ordinal);
        Assert.Contains(TestTasks.RepositoryUrl, notification.Message, StringComparison.Ordinal);
        Assert.Contains($"#{PullRequestNumber}", notification.Message, StringComparison.Ordinal);
        Assert.Contains(Head, notification.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consensus_for_a_task_that_did_not_originate_in_telegram_writes_no_notification()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);

        await ApproveAsync(seed);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Equal(TaskState.Done, (await verify.Tasks.SingleAsync(t => t.TaskId == seed.TaskId)).State);
        Assert.Empty(await verify.TelegramNotifications.ToListAsync());
    }

    [Fact]
    public async Task A_reconciler_run_after_consensus_writes_no_second_notification_and_the_index_refuses_one()
    {
        var seed = await SeedRoundAsync(TaskState.Ready, round: 1, withReviewer: false);
        await using (var origin = await fixture.CreateDbContextAsync())
        {
            await SeedTelegramOriginAsync(origin, seed.TaskId);
        }

        await ApproveAsync(seed);

        // A second pass over a finished task finds nothing to advance, so it cannot notify twice.
        await using (var rerun = await fixture.CreateDbContextAsync())
        {
            var github = new ScriptedGitHubRepositoryClient();
            github.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));
            await Store(rerun, Observation(ReviewCheck.Success), github)
                .ReconcileAsync(Now.AddMinutes(2), maxIterations: 10, CancellationToken.None);
        }

        await using var verify = await fixture.CreateDbContextAsync();
        var existing = await verify.TelegramNotifications.SingleAsync();

        verify.TelegramNotifications.Add(new TelegramNotificationRecord
        {
            BotId = existing.BotId,
            ChatId = existing.ChatId,
            TaskId = existing.TaskId,
            RequirementsRevision = existing.RequirementsRevision,
            Round = existing.Round,
            PullRequestNumber = existing.PullRequestNumber,
            HeadSha = existing.HeadSha,
            Message = existing.Message,
            State = nameof(TelegramNotificationState.Pending),
            Attempts = 0,
            CreatedAt = Now,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => verify.SaveChangesAsync());
    }

    [Fact]
    public async Task A_task_capped_without_approval_sends_no_notification()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using (var origin = await fixture.CreateDbContextAsync())
        {
            await SeedTelegramOriginAsync(origin, seed.TaskId);
        }

        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(
            Diff,
            ReviewState.ChangesRequested,
            comment: "Still wrong."));

        await Store(db, Observation(ReviewCheck.Success), github, maxRounds: 1)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        var iteration = await db.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.RoundCapReached, iteration.Outcome);
        Assert.Empty(await db.TelegramNotifications.ToListAsync());
    }

    [Fact]
    public async Task A_cancelled_task_sends_no_notification()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            await SeedTelegramOriginAsync(setup, seed.TaskId);
            await setup.Tasks
                .Where(t => t.TaskId == seed.TaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.State, TaskState.Cancelled));
        }

        await using var db = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));

        await Store(db, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        Assert.Equal(TaskState.Cancelled, (await db.Tasks.SingleAsync(t => t.TaskId == seed.TaskId)).State);
        Assert.Empty(await db.TelegramNotifications.ToListAsync());
    }

    [Fact]
    public async Task A_superseded_round_sends_no_notification()
    {
        var seed = await SeedRoundAsync(
            TaskState.Review,
            round: 1,
            withReviewer: true,
            finishReviewer: true);
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            await SeedTelegramOriginAsync(setup, seed.TaskId);
            setup.TaskRevisions.Add(new TaskRevisionRecord
            {
                TaskId = seed.TaskId,
                RequirementsRevision = seed.RequirementsRevision + 1,
                Instruction = "Use the new requirements.",
                RepositoryUrl = TestTasks.RepositoryUrl,
                Branch = TestTasks.Branch,
                CreatedAt = Now,
            });
            await setup.SaveChangesAsync();
        }

        await using var verify = await fixture.CreateDbContextAsync();
        var github = new ScriptedGitHubRepositoryClient();
        github.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));

        await Store(verify, Observation(ReviewCheck.Success), github)
            .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);

        var iteration = await verify.TaskIterations.SingleAsync(i => i.TaskId == seed.TaskId);
        Assert.Equal(TaskIterationOutcome.Superseded, iteration.Outcome);
        Assert.Empty(await verify.TelegramNotifications.ToListAsync());
    }

    /// <summary>
    /// Starts the reviewer, finishes it, and reconciles once more so the approved current SHA moves the task
    /// to <c>Done</c> through the store's own transaction.
    /// </summary>
    private async Task ApproveAsync(Seed seed)
    {
        await using (var first = await fixture.CreateDbContextAsync())
        {
            var github = new ScriptedGitHubRepositoryClient();
            github.EnqueueReview(ObservedReview(Diff));
            await Store(first, Observation(ReviewCheck.Success), github)
                .ReconcileAsync(Now, maxIterations: 10, CancellationToken.None);
        }

        await using (var between = await fixture.CreateDbContextAsync())
        {
            var reviewerRunId = await between.AgentRuns
                .Where(r => r.TaskId == seed.TaskId && r.IterationRole == IterationRole.Reviewer)
                .Select(r => r.RunId)
                .SingleAsync();
            await FinishRunAsync(between, reviewerRunId);
        }

        await using var restarted = await fixture.CreateDbContextAsync();
        var approved = new ScriptedGitHubRepositoryClient();
        approved.EnqueueReview(ObservedReview(Diff, ReviewState.Approved));
        await Store(restarted, Observation(ReviewCheck.Success), approved)
            .ReconcileAsync(Now.AddMinutes(1), maxIterations: 10, CancellationToken.None);
    }

    private static async Task SeedTelegramOriginAsync(ControlPlaneDbContext db, long taskId)
    {
        db.TelegramUpdates.Add(new TelegramUpdateRecord
        {
            BotId = 123456,
            UpdateId = 41,
            ChatId = -100,
            SenderNumericId = 12345,
            PollerGeneration = 1,
            MessageId = 9,
            TaskId = taskId,
            OccurredAt = Now,
        });

        await db.SaveChangesAsync();
    }

    private static async Task FinishRunAsync(ControlPlaneDbContext db, long runId)
    {
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        run.State = AgentRunState.Finished;
        run.Outcome = AgentRunOutcome.Completed;
        run.FinishedAt = Now;
        await db.SaveChangesAsync();
    }

    private static PostgresTaskIterationStore Store(
        ControlPlaneDbContext db,
        IRunObservationStore observations,
        IGitHubRepositoryClient github,
        int maxRounds = 3) =>
        new(
            db,
            observations,
            github,
            new TaskIterationOptions
            {
                MaxRounds = maxRounds,
                MaxIterationsPerPass = 10,
                RunLifetime = TimeSpan.FromMinutes(90),
            },
            NullLogger<PostgresTaskIterationStore>.Instance);

    private static FixedRunObservationStore Observation(ReviewCheck check) => new(new RunPullRequestState(
        new RunPullRequestObservation(
            Head,
            PullRequestNumber,
            "https://github.com/acme/repo/pull/7",
            Head,
            check == ReviewCheck.Success ? PullRequestCheckState.Success : PullRequestCheckState.Failure,
            Now),
        null,
        Now));

    private static GitHubPullRequestReviewOutcome.Observed ObservedReview(
        string diff,
        ReviewState state = ReviewState.None,
        string? reviewBody = null,
        string? comment = null,
        string commitSha = Head,
        string? contextHeadSha = null,
        DateTimeOffset? submittedAt = null)
    {
        var reviewState = state == ReviewState.Approved
            ? PullRequestReviewState.Approved
            : PullRequestReviewState.ChangesRequested;
        var reviews = state == ReviewState.None
            ? new List<PullRequestReview>()
            : [new PullRequestReview(
                1,
                "boundwright-reviewer",
                reviewState,
                commitSha,
                reviewBody,
                submittedAt ?? Now.AddMinutes(1))];

        var comments = comment is null
            ? new List<PullRequestReviewComment>()
            : [new PullRequestReviewComment(
                2,
                "boundwright-reviewer",
                "src/Parser.cs",
                12,
                comment,
                Now.AddMinutes(2))];

        return new GitHubPullRequestReviewOutcome.Observed(
            new PullRequestReviewContext(
                PullRequestNumber,
                contextHeadSha ?? Head,
                diff,
                reviews,
                comments));
    }

    private async Task<Seed> SeedRoundAsync(
        TaskState taskState,
        long round,
        bool withReviewer,
        bool finishReviewer = false)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var taskId = await TestTasks.SeedAsync(db, _projectId);
        await db.Tasks
            .Where(t => t.TaskId == taskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.State, taskState));

        var devRun = NewRun(taskId, Boundwright.Contracts.Tasks.TaskRevision.FirstRevision, round, IterationRole.Developer, finish: true);
        var devRecord = AgentRunRecord.FromDomain(devRun);
        db.AgentRuns.Add(devRecord);
        await db.SaveChangesAsync();

        var iteration = new TaskIterationRecord
        {
            TaskId = taskId,
            RequirementsRevision = Boundwright.Contracts.Tasks.TaskRevision.FirstRevision,
            Round = round,
            DevRunId = devRecord.RunId,
            CreatedAt = Now,
            UpdatedAt = Now,
        };

        if (withReviewer)
        {
            var reviewer = NewRun(taskId, Boundwright.Contracts.Tasks.TaskRevision.FirstRevision, round, IterationRole.Reviewer, finish: finishReviewer);
            var reviewerRecord = AgentRunRecord.FromDomain(reviewer);
            db.AgentRuns.Add(reviewerRecord);
            await db.SaveChangesAsync();

            iteration.ReviewerRunId = reviewerRecord.RunId;
            iteration.PullRequestNumber = PullRequestNumber;
            iteration.ReviewTargetSha = Head;
        }

        db.TaskIterations.Add(iteration);
        await db.SaveChangesAsync();

        return new Seed(taskId, Boundwright.Contracts.Tasks.TaskRevision.FirstRevision, devRecord.RunId, iteration.ReviewerRunId);
    }

    private AgentRun NewRun(
        long taskId,
        long revision,
        long? round,
        IterationRole? role,
        bool finish)
    {
        var run = new AgentRun
        {
            RunId = 0,
            ProjectId = _projectId,
            TaskId = taskId,
            RequirementsRevision = revision,
            RepositoryUrl = TestTasks.RepositoryUrl,
            Branch = TestTasks.Branch,
            Instruction = TestTasks.Instruction,
            AgentId = role == IterationRole.Reviewer ? LoopAgentIds.Reviewer : LoopAgentIds.Developer,
            AttemptId = $"attempt-{Guid.NewGuid():n}",
            Round = round,
            IterationRole = role,
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);

        if (finish)
        {
            run.TryTransition(AgentRunState.Terminating, Now);
            run.SetOutcome(AgentRunOutcome.Completed);
            run.TryTransition(AgentRunState.Finished, Now);
        }

        return run;
    }

    private sealed record Seed(long TaskId, long RequirementsRevision, long DevRunId, long? ReviewerRunId);

    private enum ReviewState
    {
        None,
        Approved,
        ChangesRequested,
    }

    private enum ReviewCheck
    {
        Success,
        Failure,
    }

    private sealed class FixedRunObservationStore(RunPullRequestState? state) : IRunObservationStore
    {
        public Task<bool> ObserveAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<int> ObservePendingAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<RunPullRequestState?> FindAsync(long runId, long projectId, CancellationToken cancellationToken) =>
            Task.FromResult(state);
    }
}
