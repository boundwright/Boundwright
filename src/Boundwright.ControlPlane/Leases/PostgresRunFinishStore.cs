using Boundwright.Contracts.Events;
using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Leases;

/// <summary>
/// Records the runtime's finish report in PostgreSQL. The transaction locks the run then its lease — the order
/// every lease-scoped write uses — so a report cannot race a claim, heartbeat, command pull, or the deadline
/// reconciler for the same run. The transition and its events commit together; the credential revoke precedes the
/// commit, so a Gateway refusal rolls the transition back instead of leaving a finished run with a live token.
/// SPEC §11.2, §11.3, §11.4, §15.2, ADR-0023, ADR-0026.
/// </summary>
/// <remarks>
/// A repeat is answered from the row without writing: a report that was already applied must not append a second
/// <c>RunFinished</c>. Only a run that reached <c>Finished</c> through this report and carries the same outcome is
/// treated as a repeat; a run the platform ended for another reason keeps the state and outcome it decided.
/// </remarks>
public sealed class PostgresRunFinishStore(
    ControlPlaneDbContext db,
    ILifecycleGatewayClient gateway,
    ILogger<PostgresRunFinishStore> logger) : IRunFinishStore
{
    public async Task<RunFinishResult> ReportFinishedAsync(
        string workerId,
        long runId,
        long leaseId,
        long leaseEpoch,
        AgentRunOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseId);

        try
        {
            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, outcome, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // The event's per-run sequence lost a race with another writer. The transaction rolled back, so
            // retry once: the retry re-reads the row, recomputes the sequence, and becomes a no-op if the first
            // attempt actually committed. ADR-0023.
            db.ChangeTracker.Clear();
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Retrying the run-finish report for {RunId} after a sequence collision.", runId);
            }

            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, outcome, now, cancellationToken);
        }
    }

    private async Task<RunFinishResult> ReportOnceAsync(
        string workerId,
        long runId,
        long leaseId,
        long leaseEpoch,
        AgentRunOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.RunNotFound();
        }

        var leaseRecord = await RowLocks.LockLeaseAsync(db, leaseId, cancellationToken);
        if (leaseRecord is null || leaseRecord.RunId != runId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.Refused(LeaseFence.Lapsed);
        }

        var lease = leaseRecord.ToDomain();

        // Identity and epoch first, then the repeat question, and only then the write fence. The order is load-bearing:
        // the first report ends the lease, so a retry arrives on a lease that is no longer live. Checking liveness before
        // the repeat would answer an idempotent retry with 409, and checking the run's state first would hide whether the
        // recorded outcome is this report's. Every other path uses CheckWrite, which layers state and liveness in the one
        // order that suits a live writer.
        var authority = lease.CheckAuthority(record.LeaseEpoch, workerId, leaseEpoch);
        if (authority != LeaseFence.Accepted)
        {
            // A partitioned Supervisor must not finish a run it no longer holds, even if its adapter really did exit.
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.Refused(authority);
        }

        if (record.State == AgentRunState.Finished)
        {
            // A retry of this same report is satisfied by the row it already wrote. A run the platform ended —
            // by deadline, grace, Kill, or Cancel — does not match, because its recorded outcome is not this
            // claim; returning success would pretend the platform adopted a decision it did not make.
            await transaction.CommitAsync(cancellationToken);
            return IsRepeat(record, outcome)
                ? new RunFinishResult.Recorded(record.State, outcome)
                : new RunFinishResult.NotFinishable(record.State);
        }

        var fence = lease.CheckWrite(record.LeaseEpoch, workerId, leaseEpoch, record.State, now);
        if (fence != LeaseFence.Accepted)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.Refused(fence);
        }

        var run = record.ToDomain();
        if (!run.TryComplete(outcome, now))
        {
            // Pending has no attempt to end; a terminal report from Starting is the explicit startup-failure path
            // above. Terminating/Checkpointing are already the platform's decision, and a Finalizing run can carry an
            // operator's Cancelled outcome that this report must not rewrite. An early or late report changes nothing.
            // SPEC §9.1, §11.2, §11.4, §16.5.
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.NotFinishable(record.State);
        }

        Save(record, run);

        // Finished revokes every scope, so the attempt token cannot outlive the run. The call precedes the commit
        // because a Gateway refusal must roll the transition back; the reconciler's retry is not the primary path.
        // SPEC §15.2, ADR-0026.
        var (revoked, revocationFailure) = await RevokeCredentialsAsync(record, cancellationToken);
        if (revocationFailure is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new RunFinishResult.CredentialOperationFailed(revocationFailure);
        }

        var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);

        if (run.TerminationReason is { } reason)
        {
            // A startup-failure report passes through Terminating, and every other writer that enters that state appends
            // AgentTerminated in the same transaction (ADR-0023). The vocabulary has a name for it, and the report is the
            // platform's own record of what ended the run, so its source is Observed. The payload keeps the reconciler's
            // shape, with the state this event describes — the run is Finished by the time it commits.
            AgentEventLog.Append(
                db,
                runId,
                sequence++,
                AgentEventNames.AgentTerminated,
                AgentEventSource.Observed,
                now,
                new
                {
                    runId = run.RunId,
                    attemptId = run.AttemptId,
                    reason = reason.ToString(),
                    state = AgentRunState.Terminating.ToString(),
                    deadline = run.Deadline,
                });
        }

        AgentEventLog.Append(
            db,
            runId,
            sequence++,
            AgentEventNames.RunFinished,
            AgentEventSource.Observed,
            now,
            new
            {
                runId = run.RunId,
                attemptId = run.AttemptId,
                outcome = run.Outcome?.ToString(),
                state = run.State.ToString(),
                version = run.Version,
                finishedAt = run.FinishedAt,
            });

        if (revoked)
        {
            AgentEventLog.Append(
                db,
                runId,
                sequence,
                AgentEventNames.CredentialRevoked,
                AgentEventSource.Observed,
                now,
                new
                {
                    runId = run.RunId,
                    attemptId = run.AttemptId,
                    scope = "all",
                });
        }

        // The run is terminal, so the lease that fenced it grants nothing more. Ending it in this transaction is what
        // lets the Worker's next heartbeat answer "run finished" instead of accepting a renewal forever: without it the
        // holder kept the lease, kept polling a run that was over, and did not claim the next run until the lease's own
        // expiry swept it (#117). EndedAt is the release instant, not ExpiresAt, so the lease-ends metric reports this as
        // a deliberate stop rather than work that ran out of time (SPEC §16.11).
        if (leaseRecord.EndedAt is null)
        {
            leaseRecord.EndedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new RunFinishResult.Recorded(run.State, outcome);
    }

    /// <summary>
    /// Withdraws the attempt's credentials when the run still records one. The Gateway is authoritative: an attempt
    /// it no longer knows cannot be revoked and is a failure, while a known attempt with nothing live is already in
    /// the desired state. A successful withdrawal clears the expiry so the reconciler does not try again. The
    /// installation token is withdrawn by the lease release, not by this transition. SPEC §15.2, ADR-0026.
    /// </summary>
    private async Task<(bool Revoked, string? Failure)> RevokeCredentialsAsync(
        AgentRunRecord record,
        CancellationToken cancellationToken)
    {
        if (gateway is DisabledLifecycleGatewayClient || record.CredentialExpiresAt is null)
        {
            return (false, null);
        }

        RevocationOutcome outcome;
        try
        {
            outcome = await gateway.RevokeAttemptAsync(record.AttemptId, scope: null, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            logger.LogWarning(ex, "Gateway unreachable while revoking attempt {AttemptId}.", record.AttemptId);
            return (false, "The LLM Gateway was unreachable while revoking the attempt credentials.");
        }

        if (!outcome.AttemptFound)
        {
            logger.LogWarning(
                "The Gateway does not know attempt {AttemptId}; its credential cannot be revoked and the run cannot be finished by this report.",
                record.AttemptId);
            return (false, "The LLM Gateway does not know the attempt, so its credentials cannot be revoked.");
        }

        record.CredentialExpiresAt = null;
        return (outcome.RevokedCount > 0, null);
    }

    /// <summary>
    /// Whether a finished row is the result of this exact report. A report that finished a <c>Running</c> run has no
    /// termination reason; a startup-failure report carries
    /// <see cref="RunTerminationReason.ExitedBeforeStart"/> and is still this report's. Either way the recorded
    /// outcome must match. A deadline or grace termination records its own reason and a different outcome; an
    /// operator's Kill/Cancel records its own outcome. Neither is a repeat. SPEC §11.2, §11.4.
    /// </summary>
    private static bool IsRepeat(AgentRunRecord record, AgentRunOutcome outcome) =>
        record.TerminationReason is null or RunTerminationReason.ExitedBeforeStart
        && record.Outcome == outcome;

    private static void Save(AgentRunRecord record, AgentRun run)
    {
        record.State = run.State;
        record.Outcome = run.Outcome;
        record.Version = run.Version;
        record.LeaseEpoch = run.LeaseEpoch;
        record.StartedAt = run.StartedAt;
        record.FinishedAt = run.FinishedAt;
        record.TerminationReason = run.TerminationReason;
        record.GraceExpiresAt = run.GraceExpiresAt;
    }
}
