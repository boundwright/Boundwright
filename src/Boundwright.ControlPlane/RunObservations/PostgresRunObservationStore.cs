using Boundwright.Contracts.GitHub;
using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlane.Persistence;
using Boundwright.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.RunObservations;

/// <summary>
/// Reads a finished run's branch from GitHub and records the observation beside the run. The GitHub call happens
/// outside every transaction, so a slow external read never holds a run row; the write then locks the run, rejects
/// a stale observation, and replaces the row. A second observation therefore wins by its own instant, and a
/// force-push replaces the SHA rather than leaving the old one current. SPEC §11.4, §12.3, LC-06.
/// </summary>
public sealed class PostgresRunObservationStore(
    ControlPlaneDbContext db,
    IGitHubRepositoryClient github,
    RunObservationOptions options,
    ILogger<PostgresRunObservationStore> logger) : IRunObservationStore
{
    /// <summary>The observation reason is a bounded operator-facing string; the longest reason is far shorter.</summary>
    private const int MaxReasonLength = 512;

    public async Task<bool> ObserveAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var run = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.RunId == runId && r.State == AgentRunState.Finished)
            .Select(r => new { r.RunId, r.RepositoryUrl, r.Branch })
            .SingleOrDefaultAsync(cancellationToken);

        if (run is null)
        {
            // A run that is not finished has nothing published yet; observation is a post-run fact.
            return false;
        }

        GitHubRepositoryObservationOutcome outcome;
        try
        {
            outcome = await github.ObserveAsync(run.RepositoryUrl, run.Branch, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "GitHub unreachable while observing run {RunId}; the observation is absent.", runId);
            outcome = new GitHubRepositoryObservationOutcome.Unavailable(
                "GitHub was unreachable while the branch was being observed.");
        }

        return await RecordAsync(runId, outcome, now, cancellationToken);
    }

    public async Task<int> ObservePendingAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);

        var candidates = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.State == AgentRunState.Finished)
            .Where(r => !db.RunPullRequests.Any(o => o.RunId == r.RunId
                && (
                    // A permanent failure with no retry bound is settled: retrying it would repeat an answer that
                    // cannot change. A transient failure and a successful observation both carry NextAttemptAt,
                    // and become candidates once that bound is due.
                    (o.UnavailableReason != null && o.NextAttemptAt == null)
                    || (o.NextAttemptAt != null && o.NextAttemptAt > now))))
            // Due refreshes come before first observations and the oldest wait, so a large finished history cannot
            // keep a never-observed run or an overdue refresh out of every bounded pass.
            .OrderBy(r => db.RunPullRequests
                .Where(o => o.RunId == r.RunId)
                .Select(o => o.NextAttemptAt)
                .FirstOrDefault() ?? r.FinishedAt)
            .ThenBy(r => r.FinishedAt)
            .ThenBy(r => r.RunId)
            .Take(maxRuns)
            .Select(r => r.RunId)
            .ToListAsync(cancellationToken);

        var changed = 0;
        foreach (var runId in candidates)
        {
            try
            {
                if (await ObserveAsync(runId, now, cancellationToken))
                {
                    changed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One run's database or GitHub failure must not end the sweep. The next pass retries it because the
                // candidate query still finds it: no successful row was written.
                logger.LogError(ex, "Could not observe run {RunId}; the next pass will retry.", runId);
            }
        }

        return changed;
    }

    public async Task<RunPullRequestState?> FindAsync(
        long runId,
        long projectId,
        CancellationToken cancellationToken)
    {
        var row = await db.RunPullRequests
            .AsNoTracking()
            .Where(o => o.RunId == runId)
            .Join(
                db.AgentRuns.Where(r => r.RunId == runId && r.ProjectId == projectId),
                o => o.RunId,
                r => r.RunId,
                (o, _) => o)
            .SingleOrDefaultAsync(cancellationToken);

        return row?.ToDomain();
    }

    /// <summary>
    /// Writes one observation under the run's lock. <paramref name="now"/> is both the observation instant and the
    /// stale guard: a response from an earlier attempt that commits after a newer one is discarded, so the row
    /// always names the latest answer GitHub gave. SPEC §11.4, §12.3.
    /// </summary>
    private async Task<bool> RecordAsync(
        long runId,
        GitHubRepositoryObservationOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var run = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (run is null || run.State != AgentRunState.Finished)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var row = await db.RunPullRequests.SingleOrDefaultAsync(o => o.RunId == runId, cancellationToken);
        if (row?.AttemptedAt is { } attemptedAt && attemptedAt > now)
        {
            // A newer observation already committed. This response was read earlier, so it is not current.
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (row is null)
        {
            row = new RunPullRequestRecord { RunId = runId };
            db.RunPullRequests.Add(row);
        }

        row.AttemptedAt = now;

        switch (outcome)
        {
            case GitHubRepositoryObservationOutcome.Observed observed
                when !string.IsNullOrWhiteSpace(observed.BranchHeadSha):
                row.BranchHeadSha = observed.BranchHeadSha;
                row.PullRequestNumber = observed.PullRequest?.Number;
                row.PullRequestUrl = observed.PullRequest?.Url;
                row.PullRequestHeadSha = observed.PullRequest?.HeadSha;
                row.CheckState = observed.PullRequest?.CheckState ?? PullRequestCheckState.Unknown;
                row.ObservedAt = now;
                // A finished run can be force-pushed or have its checks finish after this answer. Keep the row
                // fresh rather than freezing the first successful read; the next due observation replaces it.
                row.NextAttemptAt = now + options.RefreshInterval;
                row.UnavailableReason = null;
                break;

            case GitHubRepositoryObservationOutcome.Observed:
            case GitHubRepositoryObservationOutcome.Unavailable:
                // Clear any previous observation: a failed read after a force-push must not leave an old SHA
                // looking current, and an empty SHA would read as "no pull request". The reason is the only
                // durable statement the platform can make.
                row.BranchHeadSha = null;
                row.PullRequestNumber = null;
                row.PullRequestUrl = null;
                row.PullRequestHeadSha = null;
                row.CheckState = null;
                row.ObservedAt = null;
                var unavailable = outcome as GitHubRepositoryObservationOutcome.Unavailable;
                row.NextAttemptAt = unavailable?.Retryable == false ? null : now + options.RetryInterval;
                row.UnavailableReason = Truncate(
                    unavailable?.Reason ?? "GitHub returned an observation without a branch head SHA.",
                    MaxReasonLength);
                break;

            default:
                throw new InvalidOperationException($"Unhandled observation outcome {outcome.GetType().Name}.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
