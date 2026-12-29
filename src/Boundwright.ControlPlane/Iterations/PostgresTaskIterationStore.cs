using System.Globalization;
using Boundwright.Contracts.Events;
using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Tasks;
using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.RunObservations;
using Boundwright.Integrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using WorkTask = Boundwright.Contracts.Tasks.Task;

namespace Boundwright.ControlPlane.Iterations;

/// <summary>
/// The dev↔review loop in PostgreSQL. It reads the iteration table, not an in-memory counter; each round is
/// advanced in one locked transaction that changes the task, creates at most one run, and appends the events that
/// describe the change. GitHub is read outside the locks, so a slow external call never holds a task row.
/// SPEC §5 steps 7–9, §11.1, ADR-0023.
/// </summary>
/// <remarks>
/// The two concurrency guarantees are in the database: the iteration primary key makes one row per
/// <c>(TaskId, RequirementsRevision, Round)</c>, and the filtered unique index on
/// <c>agent_runs (TaskId, RequirementsRevision, Round, IterationRole)</c> makes at most one developer and one
/// reviewer run per round. A losing instance rolls back and treats the winner's row as the answer.
/// </remarks>
public sealed class PostgresTaskIterationStore(
    ControlPlaneDbContext db,
    IRunObservationStore observations,
    IGitHubRepositoryClient github,
    TaskIterationOptions options,
    ILogger<PostgresTaskIterationStore> logger) : ITaskIterationStore
{
    public async Task<int> ReconcileAsync(
        DateTimeOffset now,
        int maxIterations,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);

        var changed = await BootstrapFirstRoundsAsync(now, maxIterations, cancellationToken);
        var candidates = await CandidateIterationsAsync(maxIterations, cancellationToken);

        foreach (var key in candidates)
        {
            try
            {
                if (await AdvanceIterationAsync(key, now, cancellationToken))
                {
                    changed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One round's database or GitHub failure must not end the pass. The next pass retries it because no
                // completed row was written for the step that failed.
                logger.LogError(ex, "Could not advance task {TaskId} round {Round}; the next pass will retry.", key.TaskId, key.Round);
            }
        }

        return changed;
    }

    public async Task<TaskIteration?> FindAsync(
        long taskId,
        long projectId,
        long requirementsRevision,
        long round,
        CancellationToken cancellationToken)
    {
        var row = await db.TaskIterations
            .AsNoTracking()
            .Where(i => i.TaskId == taskId
                && i.RequirementsRevision == requirementsRevision
                && i.Round == round)
            .Join(
                db.Tasks.Where(t => t.TaskId == taskId && t.ProjectId == projectId),
                i => i.TaskId,
                t => t.TaskId,
                (i, _) => i)
            .SingleOrDefaultAsync(cancellationToken);

        return row?.ToDomain();
    }

    /// <summary>
    /// A finished developer run created before the loop existed is the first round's developer run. Recording that
    /// as an iteration row is what makes the loop durable from its first observed state rather than depending on a
    /// caller to create the row. The row and the run's role are written in one transaction. SPEC §5 steps 5–9.
    /// </summary>
    private async Task<int> BootstrapFirstRoundsAsync(
        DateTimeOffset now,
        int maxRuns,
        CancellationToken cancellationToken)
    {
        var candidates = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.State == AgentRunState.Finished
                && r.Round == null
                && r.IterationRole == null)
            .Where(r => !db.TaskIterations.Any(i =>
                i.TaskId == r.TaskId && i.RequirementsRevision == r.RequirementsRevision))
            // Only the current revision may begin a loop. A newer revision supersedes what an old run executed.
            .Where(r => !db.TaskRevisions.Any(rev =>
                rev.TaskId == r.TaskId && rev.RequirementsRevision > r.RequirementsRevision))
            // A terminal task has nothing left for the loop to do.
            .Where(r => db.Tasks.Any(t => t.TaskId == r.TaskId
                && t.State != TaskState.Done
                && t.State != TaskState.Cancelled
                && t.State != TaskState.Superseded))
            .OrderBy(r => r.FinishedAt)
            .ThenBy(r => r.RunId)
            .Take(maxRuns)
            .Select(r => new { r.RunId, r.TaskId, r.RequirementsRevision })
            .ToListAsync(cancellationToken);

        var changed = 0;

        foreach (var candidate in candidates)
        {
            try
            {
                if (await BootstrapRoundAsync(candidate.RunId, candidate.TaskId, candidate.RequirementsRevision, now, cancellationToken))
                {
                    changed++;
                }
            }
            catch (DbUpdateException ex) when (IsLostRoundRace(ex))
            {
                db.ChangeTracker.Clear();
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Another instance recorded the first round for task {TaskId}.", candidate.TaskId);
                }
            }
        }

        return changed;
    }

    private async Task<bool> BootstrapRoundAsync(
        long runId,
        long taskId,
        long requirementsRevision,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var task = await RowLocks.LockTaskAsync(db, taskId, cancellationToken);
        if (task is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (await db.TaskIterations.AnyAsync(
            i => i.TaskId == taskId && i.RequirementsRevision == requirementsRevision,
            cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var run = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (run is null
            || run.State != AgentRunState.Finished
            || run.Round is not null
            || run.IterationRole is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        run.Round = 1;
        run.IterationRole = IterationRole.Developer;

        db.TaskIterations.Add(new TaskIterationRecord
        {
            TaskId = taskId,
            RequirementsRevision = requirementsRevision,
            Round = 1,
            DevRunId = runId,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<List<IterationKey>> CandidateIterationsAsync(
        int maxIterations,
        CancellationToken cancellationToken) =>
        await db.TaskIterations
            .AsNoTracking()
            .Where(i => i.Outcome == null)
            .Where(i => db.Tasks.Any(t => t.TaskId == i.TaskId
                && t.State != TaskState.Done
                && t.State != TaskState.Cancelled
                && t.State != TaskState.Superseded))
            .Where(i => db.AgentRuns.Any(r => r.RunId == i.DevRunId && r.State == AgentRunState.Finished))
            .Where(i => i.ReviewerRunId == null
                || (i.Verdict == null
                    && db.AgentRuns.Any(r => r.RunId == i.ReviewerRunId && r.State == AgentRunState.Finished)))
            .OrderBy(i => i.UpdatedAt)
            .ThenBy(i => i.TaskId)
            .ThenBy(i => i.Round)
            .Take(maxIterations)
            .Select(i => new IterationKey(i.TaskId, i.RequirementsRevision, i.Round))
            .ToListAsync(cancellationToken);

    private async Task<bool> AdvanceIterationAsync(
        IterationKey key,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var iteration = await db.TaskIterations
            .AsNoTracking()
            .Where(i => i.TaskId == key.TaskId
                && i.RequirementsRevision == key.RequirementsRevision
                && i.Round == key.Round)
            .Select(i => new
            {
                i.ReviewerRunId,
                i.Verdict,
                i.Outcome,
                i.DevRunId,
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (iteration is null || iteration.Outcome is not null)
        {
            return false;
        }

        if (await StopSupersededAsync(key, now, cancellationToken))
        {
            return false;
        }

        var devRun = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.RunId == iteration.DevRunId)
            .Select(r => new
            {
                r.RunId,
                r.ProjectId,
                r.RepositoryUrl,
                r.State,
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (devRun is null || devRun.State != AgentRunState.Finished)
        {
            return false;
        }

        if (iteration.ReviewerRunId is null)
        {
            return await StartReviewerAsync(key, devRun.RunId, devRun.ProjectId, devRun.RepositoryUrl, now, cancellationToken);
        }

        if (iteration.Verdict is not null)
        {
            return false;
        }

        var reviewer = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.RunId == iteration.ReviewerRunId)
            .Select(r => new { r.State, r.StartedAt, r.CreatedAt })
            .SingleOrDefaultAsync(cancellationToken);

        return reviewer is { State: AgentRunState.Finished }
            && await DecideVerdictAsync(
                key,
                devRun.RunId,
                devRun.ProjectId,
                devRun.RepositoryUrl,
                reviewer.StartedAt ?? reviewer.CreatedAt,
                now,
                cancellationToken);
    }

    private async Task<bool> StartReviewerAsync(
        IterationKey key,
        long devRunId,
        long projectId,
        string repositoryUrl,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var observation = await observations.FindAsync(devRunId, projectId, cancellationToken);
        if (observation?.Observation is not { PullRequestNumber: { } pullRequestNumber } observed)
        {
            // A developer run with no pull request has nothing to review yet. Observation is refreshed, so a later
            // push makes this round eligible without a second state counter.
            return false;
        }

        var headSha = observed.PullRequestHeadSha ?? observed.BranchHeadSha;
        if (string.IsNullOrWhiteSpace(headSha))
        {
            return false;
        }

        var reviewOutcome = await github.ReadReviewContextAsync(repositoryUrl, pullRequestNumber, cancellationToken);
        if (reviewOutcome is not GitHubPullRequestReviewOutcome.Observed reviewed)
        {
            if (reviewOutcome is GitHubPullRequestReviewOutcome.Unavailable { Retryable: false } permanent)
            {
                logger.LogWarning(
                    "Stopping task {TaskId} round {Round}: GitHub will not provide the review context: {Reason}",
                    key.TaskId,
                    key.Round,
                    permanent.Reason);
                return await StopIterationAsync(key, TaskIterationOutcome.ReviewUnavailable, now, cancellationToken);
            }

            var unavailable = reviewOutcome as GitHubPullRequestReviewOutcome.Unavailable;
            logger.LogWarning(
                "Could not read pull request #{PullRequest} for task {TaskId} round {Round}: {Reason}",
                pullRequestNumber,
                key.TaskId,
                key.Round,
                unavailable?.Reason ?? "GitHub returned no review context.");
            return false;
        }

        if (!string.Equals(reviewed.Context.HeadSha, headSha, StringComparison.Ordinal))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "GitHub head moved from the observed SHA for task {TaskId} round {Round}; waiting for the observation refresh.",
                    key.TaskId,
                    key.Round);
            }

            return false;
        }

        var revision = await LoadRevisionAsync(key, cancellationToken);
        if (revision is null)
        {
            return false;
        }

        var instruction = IterationInstructions.ForReviewer(
            key.TaskId,
            key.Round,
            pullRequestNumber,
            headSha,
            reviewed.Context.Diff);

        var run = CreateLoopRun(
            projectId,
            revision with { Instruction = instruction },
            LoopAgentIds.Reviewer,
            AttemptId(key, IterationRole.Reviewer),
            IterationRole.Reviewer,
            key.Round,
            now);

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var taskRecord = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
            var iteration = await RowLocks.LockIterationAsync(
                db,
                key.TaskId,
                key.RequirementsRevision,
                key.Round,
                cancellationToken);

            if (taskRecord is null || iteration is null || iteration.ReviewerRunId is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            if (await MarkSupersededIfNeededAsync(iteration, key, now, cancellationToken))
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            var devRunRecord = await RowLocks.LockRunAsync(db, devRunId, cancellationToken);
            if (devRunRecord is null || devRunRecord.State != AgentRunState.Finished)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            var events = new IterationEventStream(db);
            await EnsureTaskReviewAsync(taskRecord, revision, devRunId, now, events, cancellationToken);
            if (taskRecord.State != TaskState.Review)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            var reviewerRecord = AgentRunRecord.FromDomain(run);
            db.AgentRuns.Add(reviewerRecord);
            await db.SaveChangesAsync(cancellationToken);

            AppendRunStarted(db, reviewerRecord.RunId, run, now);

            iteration.ReviewerRunId = reviewerRecord.RunId;
            iteration.PullRequestNumber = pullRequestNumber;
            iteration.ReviewTargetSha = headSha;
            iteration.UpdatedAt = now;

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (IsLostRoundRace(ex))
        {
            db.ChangeTracker.Clear();
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Another instance started the reviewer for task {TaskId} round {Round}.", key.TaskId, key.Round);
            }
            return false;
        }
    }

    private async Task<bool> DecideVerdictAsync(
        IterationKey key,
        long devRunId,
        long projectId,
        string repositoryUrl,
        DateTimeOffset reviewerStartedAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var observation = await observations.FindAsync(devRunId, projectId, cancellationToken);
        if (observation?.Observation is not { PullRequestNumber: { } pullRequestNumber } observed)
        {
            return false;
        }

        var headSha = observed.PullRequestHeadSha ?? observed.BranchHeadSha;
        if (string.IsNullOrWhiteSpace(headSha))
        {
            return false;
        }

        var reviewOutcome = await github.ReadReviewContextAsync(repositoryUrl, pullRequestNumber, cancellationToken);
        if (reviewOutcome is not GitHubPullRequestReviewOutcome.Observed reviewed)
        {
            if (reviewOutcome is GitHubPullRequestReviewOutcome.Unavailable { Retryable: false } permanent)
            {
                logger.LogWarning(
                    "Stopping task {TaskId} round {Round}: GitHub will not provide the reviews: {Reason}",
                    key.TaskId,
                    key.Round,
                    permanent.Reason);
                return await StopIterationAsync(key, TaskIterationOutcome.ReviewUnavailable, now, cancellationToken);
            }

            var unavailable = reviewOutcome as GitHubPullRequestReviewOutcome.Unavailable;
            logger.LogWarning(
                "Could not read reviews for pull request #{PullRequest} of task {TaskId} round {Round}: {Reason}",
                pullRequestNumber,
                key.TaskId,
                key.Round,
                unavailable?.Reason ?? "GitHub returned no review context.");
            return false;
        }

        if (!string.Equals(reviewed.Context.HeadSha, headSha, StringComparison.Ordinal))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "GitHub head moved from the observed SHA for task {TaskId} round {Round}; waiting for the observation refresh.",
                    key.TaskId,
                    key.Round);
            }

            return false;
        }

        var decision = ReviewConsensus.Decide(
            reviewed.Context.Reviews,
            headSha,
            observed.CheckState,
            reviewerStartedAt);

        return decision switch
        {
            ReviewConsensusDecision.Approved =>
                await ApproveAsync(key, projectId, pullRequestNumber, headSha, now, cancellationToken),
            ReviewConsensusDecision.ChangesRequested =>
                await ReworkAsync(key, projectId, pullRequestNumber, headSha, reviewed.Context, now, cancellationToken),
            // The reviewer finished, then the head moved. The old verdict is not evidence about the new head, and
            // this round cannot start a second reviewer, so stop polling and record why. SPEC §5 step 7.
            ReviewConsensusDecision.StaleVerdict =>
                await StopIterationAsync(key, TaskIterationOutcome.StaleReview, now, cancellationToken),
            // Pending reviews and checks wait for the next pass.
            _ => false,
        };
    }

    private async Task<bool> ApproveAsync(
        IterationKey key,
        long projectId,
        int pullRequestNumber,
        string headSha,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var revision = await LoadRevisionAsync(key, cancellationToken);
        if (revision is null)
        {
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var taskRecord = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
        var iteration = await RowLocks.LockIterationAsync(
            db,
            key.TaskId,
            key.RequirementsRevision,
            key.Round,
            cancellationToken);

        if (taskRecord is null
            || iteration is null
            || iteration.Verdict is not null
            || iteration.Outcome is not null
            || iteration.ReviewerRunId is not { } reviewerRunId)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (await MarkSupersededIfNeededAsync(iteration, key, now, cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (await RowLocks.LockRunAsync(db, reviewerRunId, cancellationToken) is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var events = new IterationEventStream(db);
        await EnsureTaskReviewAsync(taskRecord, revision, reviewerRunId, now, events, cancellationToken);

        var task = RestoreTask(taskRecord, revision);
        var from = task.State;
        if (from != TaskState.Review || !task.TryTransition(TaskState.Done, now))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        taskRecord.State = task.State;
        taskRecord.UpdatedAt = task.UpdatedAt;

        await events.AppendAsync(
            reviewerRunId,
            AgentEventNames.TaskStateChanged,
            now,
            TaskStatePayload(key, from, task.State, headSha, projectId),
            cancellationToken);

        iteration.Verdict = ReviewVerdict.Approved;
        iteration.UpdatedAt = now;

        await AppendConsensusNotificationAsync(
            key,
            revision,
            pullRequestNumber,
            headSha,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Writes the one outbound notification consensus produces, in the same transaction as the
    /// <c>Review → Done</c> move: a restart between the transition and the send finds it pending rather
    /// than losing it, and the unique index on <c>(TaskId, RequirementsRevision)</c> stops a second pass
    /// from writing another. A task that did not originate in Telegram has no chat to tell, so it writes
    /// nothing. SPEC §16.10, ADR-0055.
    /// </summary>
    private async System.Threading.Tasks.Task AppendConsensusNotificationAsync(
        IterationKey key,
        TaskRevision revision,
        int pullRequestNumber,
        string headSha,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The owning chat is the one that submitted the task's most recent requirements, so a chat that
        // revised the task hears the outcome and a chat only mentioned in history does not.
        var origin = await db.TelegramUpdates
            .AsNoTracking()
            .Where(u => u.TaskId == key.TaskId)
            .OrderByDescending(u => u.OccurredAt)
            .ThenByDescending(u => u.UpdateId)
            .Select(u => new { u.BotId, u.ChatId })
            .FirstOrDefaultAsync(cancellationToken);

        if (origin is null)
        {
            return;
        }

        db.TelegramNotifications.Add(new TelegramNotificationRecord
        {
            BotId = origin.BotId,
            ChatId = origin.ChatId,
            TaskId = key.TaskId,
            RequirementsRevision = key.RequirementsRevision,
            Round = key.Round,
            PullRequestNumber = pullRequestNumber,
            HeadSha = headSha,
            Message = TelegramConsensusMessage.Compose(
                key.TaskId,
                revision.RepositoryUrl,
                pullRequestNumber,
                headSha),
            State = nameof(TelegramNotificationState.Pending),
            Attempts = 0,
            CreatedAt = now,
        });
    }

    private async Task<bool> ReworkAsync(
        IterationKey key,
        long projectId,
        int pullRequestNumber,
        string headSha,
        PullRequestReviewContext context,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (key.Round >= options.MaxRounds)
        {
            return await CapAsync(key, projectId, headSha, pullRequestNumber, now, cancellationToken);
        }

        var revision = await LoadRevisionAsync(key, cancellationToken);
        if (revision is null)
        {
            return false;
        }

        var nextRound = key.Round + 1;
        var instruction = IterationInstructions.ForDeveloperRework(
            revision.Instruction,
            nextRound,
            pullRequestNumber,
            headSha,
            context.Reviews,
            context.Comments);

        var run = CreateLoopRun(
            projectId,
            revision with { Instruction = instruction },
            LoopAgentIds.Developer,
            AttemptId(key with { Round = nextRound }, IterationRole.Developer),
            IterationRole.Developer,
            nextRound,
            now);

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var taskRecord = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
            var iteration = await RowLocks.LockIterationAsync(
                db,
                key.TaskId,
                key.RequirementsRevision,
                key.Round,
                cancellationToken);

            if (taskRecord is null
                || iteration is null
                || iteration.Verdict is not null
                || iteration.Outcome is not null
                || iteration.ReviewerRunId is not { } reviewerRunId)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            if (await MarkSupersededIfNeededAsync(iteration, key, now, cancellationToken))
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            if (await RowLocks.LockRunAsync(db, reviewerRunId, cancellationToken) is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            if (await db.TaskIterations.AnyAsync(
                i => i.TaskId == key.TaskId
                    && i.RequirementsRevision == key.RequirementsRevision
                    && i.Round == nextRound,
                cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            var events = new IterationEventStream(db);
            await EnsureTaskReviewAsync(taskRecord, revision, reviewerRunId, now, events, cancellationToken);

            var task = RestoreTask(taskRecord, revision);
            var from = task.State;
            if (!task.TryTransition(TaskState.Ready, now))
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            taskRecord.State = task.State;
            taskRecord.UpdatedAt = task.UpdatedAt;

            var developerRecord = AgentRunRecord.FromDomain(run);
            db.AgentRuns.Add(developerRecord);
            await db.SaveChangesAsync(cancellationToken);

            AppendRunStarted(db, developerRecord.RunId, run, now);

            db.TaskIterations.Add(new TaskIterationRecord
            {
                TaskId = key.TaskId,
                RequirementsRevision = key.RequirementsRevision,
                Round = nextRound,
                DevRunId = developerRecord.RunId,
                CreatedAt = now,
                UpdatedAt = now,
            });

            await events.AppendAsync(
                reviewerRunId,
                AgentEventNames.TaskStateChanged,
                now,
                TaskStatePayload(key, from, task.State, headSha, projectId),
                cancellationToken);

            iteration.Verdict = ReviewVerdict.ChangesRequested;
            iteration.UpdatedAt = now;

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (IsLostRoundRace(ex))
        {
            db.ChangeTracker.Clear();
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Another instance started task {TaskId} round {Round}; this pass created no second run.",
                    key.TaskId,
                    nextRound);
            }
            return false;
        }
    }

    private async Task<bool> CapAsync(
        IterationKey key,
        long projectId,
        string headSha,
        int pullRequestNumber,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var revision = await LoadRevisionAsync(key, cancellationToken);
        if (revision is null)
        {
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var taskRecord = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
        var iteration = await RowLocks.LockIterationAsync(
            db,
            key.TaskId,
            key.RequirementsRevision,
            key.Round,
            cancellationToken);

        if (taskRecord is null
            || iteration is null
            || iteration.Verdict is not null
            || iteration.Outcome is not null
            || iteration.ReviewerRunId is not { } reviewerRunId)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (await MarkSupersededIfNeededAsync(iteration, key, now, cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (await RowLocks.LockRunAsync(db, reviewerRunId, cancellationToken) is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var events = new IterationEventStream(db);
        await EnsureTaskReviewAsync(taskRecord, revision, reviewerRunId, now, events, cancellationToken);
        if (taskRecord.State != TaskState.Review)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        iteration.Verdict = ReviewVerdict.ChangesRequested;
        iteration.Outcome = TaskIterationOutcome.RoundCapReached;
        iteration.UpdatedAt = now;

        await events.AppendAsync(
            reviewerRunId,
            AgentEventNames.TaskIterationCapped,
            now,
            new
            {
                taskId = key.TaskId,
                requirementsRevision = key.RequirementsRevision,
                round = key.Round,
                maxRounds = options.MaxRounds,
                pullRequestNumber,
                headSha,
                projectId,
            },
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> StopSupersededAsync(
        IterationKey key,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var task = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
        var iteration = await RowLocks.LockIterationAsync(
            db,
            key.TaskId,
            key.RequirementsRevision,
            key.Round,
            cancellationToken);

        if (task is null
            || iteration is null
            || iteration.Outcome is not null
            || !await HasNewerRevisionAsync(key, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        iteration.Outcome = TaskIterationOutcome.Superseded;
        iteration.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<bool> MarkSupersededIfNeededAsync(
        TaskIterationRecord iteration,
        IterationKey key,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await HasNewerRevisionAsync(key, cancellationToken))
        {
            return false;
        }

        iteration.Outcome = TaskIterationOutcome.Superseded;
        iteration.UpdatedAt = now;
        return true;
    }

    private Task<bool> HasNewerRevisionAsync(IterationKey key, CancellationToken cancellationToken) =>
        db.TaskRevisions.AnyAsync(
            revision => revision.TaskId == key.TaskId
                && revision.RequirementsRevision > key.RequirementsRevision,
            cancellationToken);

    private async Task<bool> StopIterationAsync(
        IterationKey key,
        TaskIterationOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var revision = await LoadRevisionAsync(key, cancellationToken);
        if (revision is null)
        {
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var task = await RowLocks.LockTaskAsync(db, key.TaskId, cancellationToken);
        var iteration = await RowLocks.LockIterationAsync(
            db,
            key.TaskId,
            key.RequirementsRevision,
            key.Round,
            cancellationToken);

        if (task is null || iteration is null || iteration.Outcome is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var events = new IterationEventStream(db);
        await EnsureTaskReviewAsync(
            task,
            revision,
            iteration.ReviewerRunId ?? iteration.DevRunId,
            now,
            events,
            cancellationToken);

        if (task.State != TaskState.Review)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        iteration.Outcome = outcome;
        iteration.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Whether a <see cref="DbUpdateException"/> is one of the unique violations this loop expects when another
    /// instance wins the same round. Any other constraint failure is a bug and is surfaced, not reported as a race.
    /// </summary>
    private static bool IsLostRoundRace(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        && postgres.ConstraintName is "PK_task_iterations"
            or "IX_agent_runs_AttemptId"
            or "IX_agent_runs_TaskId_RequirementsRevision_Round_IterationRole"
            or "IX_task_iterations_DevRunId"
            or "IX_task_iterations_ReviewerRunId";

    /// <summary>
    /// Moves a task to <see cref="TaskState.Review"/> through the closed table, appending one event per edge. A task
    /// that is already in Review costs no write. The events join the same transaction as the run creation or the
    /// verdict they describe. SPEC §11.1, ADR-0023.
    /// </summary>
    private static async System.Threading.Tasks.Task EnsureTaskReviewAsync(
        TaskRecord taskRecord,
        TaskRevision revision,
        long eventRunId,
        DateTimeOffset now,
        IterationEventStream events,
        CancellationToken cancellationToken)
    {
        var task = RestoreTask(taskRecord, revision);

        while (task.State != TaskState.Review)
        {
            var next = task.State switch
            {
                TaskState.Proposed => TaskState.Ready,
                TaskState.Ready => TaskState.Running,
                TaskState.Running => TaskState.Review,
                _ => (TaskState?)null,
            };

            if (next is not { } target)
            {
                return;
            }

            var from = task.State;
            if (!task.TryTransition(target, now))
            {
                return;
            }

            await events.AppendAsync(
                eventRunId,
                AgentEventNames.TaskStateChanged,
                now,
                new
                {
                    taskId = task.TaskId,
                    requirementsRevision = revision.RequirementsRevision,
                    from = from.ToString(),
                    to = target.ToString(),
                },
                cancellationToken);
        }

        taskRecord.State = task.State;
        taskRecord.UpdatedAt = task.UpdatedAt;
    }

    private static WorkTask RestoreTask(TaskRecord record, TaskRevision revision) => WorkTask.Restore(
        record.TaskId,
        record.ProjectId,
        revision,
        record.State,
        record.CreatedAt,
        record.UpdatedAt);

    private async Task<TaskRevision?> LoadRevisionAsync(IterationKey key, CancellationToken cancellationToken)
    {
        var record = await db.TaskRevisions
            .AsNoTracking()
            .SingleOrDefaultAsync(
                r => r.TaskId == key.TaskId && r.RequirementsRevision == key.RequirementsRevision,
                cancellationToken);

        return record is null
            ? null
            : new TaskRevision(
                record.TaskId,
                record.RequirementsRevision,
                record.Instruction,
                record.RepositoryUrl,
                record.Branch,
                record.CreatedAt);
    }

    private AgentRun CreateLoopRun(
        long projectId,
        TaskRevision revision,
        string agentId,
        string attemptId,
        IterationRole role,
        long round,
        DateTimeOffset now) =>
        AgentRun.Create(
            AgentRun.UnassignedId,
            projectId,
            revision,
            agentId,
            attemptId,
            now + options.RunLifetime,
            now,
            round,
            role);

    /// <summary>
    /// The attempt id for a loop run is deterministic from the round and role. That makes a crash after the run was
    /// inserted but before the iteration row committed replay the same attempt rather than minting a second one.
    /// </summary>
    private static string AttemptId(IterationKey key, IterationRole role) => string.Create(
        CultureInfo.InvariantCulture,
        $"loop-{key.TaskId}-{key.RequirementsRevision}-{key.Round}-{(role == IterationRole.Developer ? "dev" : "review")}");

    private static void AppendRunStarted(ControlPlaneDbContext db, long runId, AgentRun run, DateTimeOffset now) =>
        AgentEventLog.Append(
            db,
            runId,
            1,
            AgentEventNames.RunStarted,
            AgentEventSource.Observed,
            now,
            new
            {
                runId,
                taskId = run.TaskId,
                requirementsRevision = run.RequirementsRevision,
                repositoryUrl = run.RepositoryUrl,
                branch = run.Branch,
                agentId = run.AgentId,
                attemptId = run.AttemptId,
                round = run.Round,
                iterationRole = run.IterationRole?.ToString(),
                state = run.State.ToString(),
                version = run.Version,
                deadline = run.Deadline,
            });

    private static object TaskStatePayload(
        IterationKey key,
        TaskState from,
        TaskState to,
        string headSha,
        long projectId) => new
        {
            taskId = key.TaskId,
            requirementsRevision = key.RequirementsRevision,
            round = key.Round,
            from = from.ToString(),
            to = to.ToString(),
            headSha,
            projectId,
        };

    private readonly record struct IterationKey(long TaskId, long RequirementsRevision, long Round);

    /// <summary>
    /// The events one pass appends to the run that caused the change. The sequence is read once per run and advanced
    /// in memory, because rows staged in the current transaction are invisible to the query that computes the
    /// maximum. The caller must hold the run's row lock before appending. SPEC §16.11, ADR-0023.
    /// </summary>
    private sealed class IterationEventStream(ControlPlaneDbContext db)
    {
        private readonly Dictionary<long, long> next = [];

        public async System.Threading.Tasks.Task AppendAsync(
            long runId,
            string type,
            DateTimeOffset occurredAt,
            object payload,
            CancellationToken cancellationToken)
        {
            if (!next.TryGetValue(runId, out var sequence))
            {
                sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
            }

            AgentEventLog.Append(db, runId, sequence, type, AgentEventSource.Observed, occurredAt, payload);
            next[runId] = sequence + 1;
        }
    }
}
