using Boundwright.Contracts.Audit;
using Boundwright.Contracts.Tasks;
using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Audit;
using Boundwright.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The durable Telegram boundary. The update key, task, revision, audit/refusal row, and offset are
/// written under one PostgreSQL transaction; a retry therefore observes the database row rather than
/// an in-process memory of what another replica did. ADR-0051, SPEC §10, §11.4.
/// </summary>
public sealed class PostgresTelegramIntakeStore(
    ControlPlaneDbContext db,
    ITelegramDirectory directory,
    ITelegramIntakeAuthorization authorization,
    IOptions<TelegramOptions> options,
    TimeProvider timeProvider) : ITelegramIntakeStore
{
    public async Task<TelegramIntakeResult> ProcessAsync(
        TelegramIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!directory.Enabled)
        {
            return new TelegramIntakeResult.Unavailable();
        }

        if (request.BotId != options.Value.BotId)
        {
            return new TelegramIntakeResult.InvalidBot();
        }

        if (!await PrepareRetryableAsync(request, cancellationToken))
        {
            return new TelegramIntakeResult.StaleGeneration();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockBotAsync(request.BotId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lease = await LockLeaseAsync(request.BotId, cancellationToken);
        if (lease is null
            || lease.Generation != request.PollerGeneration
            || lease.ExpiresAt <= now)
        {
            return new TelegramIntakeResult.StaleGeneration();
        }

        var existing = await db.TelegramUpdates
            .SingleOrDefaultAsync(
                update => update.BotId == request.BotId && update.UpdateId == request.UpdateId,
                cancellationToken);
        if (existing is not null)
        {
            var nextOffset = await AdvanceOffsetAsync(request.BotId, request.UpdateId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return existing.TaskId is { } taskId
                ? new TelegramIntakeResult.Replay(taskId, nextOffset)
                : new TelegramIntakeResult.Terminal(nextOffset);
        }

        if (!TryParseImplement(request.Text, directory, out var projectId, out var instruction))
        {
            // Unsupported messages are deliberately ignored: they are not an intake decision and
            // therefore do not get a telegram_updates row. The observed update is still terminal
            // for offset purposes so one malformed chat message cannot wedge the poller.
            var nextOffset = await AdvanceOffsetAsync(request.BotId, request.UpdateId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new TelegramIntakeResult.Terminal(nextOffset);
        }

        var decision = await authorization.AuthorizeAsync(
            request.SenderNumericId,
            request.ChatId,
            projectId,
            cancellationToken);

        if (decision is TelegramAuthorizationDecision.Refused refused)
        {
            db.TelegramRefusals.Add(new TelegramRefusalRecord
            {
                BotId = request.BotId,
                ChatId = request.ChatId,
                SenderNumericId = request.SenderNumericId,
                MessageId = request.MessageId,
                Decision = TelegramRefusalDecision.Refused,
                Reason = refused.Reason,
                OccurredAt = now,
            });
            db.TelegramUpdates.Add(NewUpdate(request, now));
            await db.SaveChangesAsync(cancellationToken);
            var nextOffset = await AdvanceOffsetAsync(request.BotId, request.UpdateId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new TelegramIntakeResult.Terminal(nextOffset, refused.Reason);
        }

        if (decision is not TelegramAuthorizationDecision.Authorized allowed)
        {
            await transaction.CommitAsync(cancellationToken);
            return new TelegramIntakeResult.Unavailable();
        }

        var taskRecord = new TaskRecord
        {
            ProjectId = allowed.ProjectId,
            State = TaskState.Proposed,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Tasks.Add(taskRecord);
        await db.SaveChangesAsync(cancellationToken);

        db.TaskRevisions.Add(new TaskRevisionRecord
        {
            TaskId = taskRecord.TaskId,
            RequirementsRevision = TaskRevision.FirstRevision,
            Instruction = instruction,
            RepositoryUrl = allowed.RepositoryUrl,
            Branch = allowed.Branch,
            CreatedAt = now,
        });
        AuditLog.Stage(db, new NewAuditEvent
        {
            ProjectId = allowed.ProjectId,
            ActorId = allowed.ActorId,
            Capability = Authorization.ControlPlaneCapabilities.Tasks,
            Decision = AuditDecision.Allowed,
            Target = AuditTarget.None,
            Reason = AuditDecisionReason.CapabilityGranted,
            OccurredAt = now,
        });
        db.TelegramUpdates.Add(NewUpdate(request, now, taskRecord.TaskId));
        await db.SaveChangesAsync(cancellationToken);
        var createdOffset = await AdvanceOffsetAsync(request.BotId, request.UpdateId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TelegramIntakeResult.Created(taskRecord.TaskId, createdOffset);
    }

    public async Task<TelegramPollerLeaseResult> AcquireLeaseAsync(
        long botId,
        string ownerId,
        CancellationToken cancellationToken)
    {
        if (!directory.Enabled || botId != options.Value.BotId)
        {
            return new TelegramPollerLeaseResult.Unavailable();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockBotAsync(botId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lease = await LockLeaseAsync(botId, cancellationToken);
        if (lease is not null && lease.ExpiresAt > now)
        {
            return new TelegramPollerLeaseResult.Refused();
        }

        var generation = lease is null ? 1 : checked(lease.Generation + 1);
        if (lease is null)
        {
            lease = new TelegramPollerLeaseRecord { BotId = botId };
            db.TelegramPollerLeases.Add(lease);
        }

        lease.OwnerId = ownerId;
        lease.Generation = generation;
        lease.ExpiresAt = now + LeaseDuration;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TelegramPollerLeaseResult.Granted(generation, lease.ExpiresAt);
    }

    public Task<TelegramPollerLeaseResult> RenewLeaseAsync(
        long botId,
        string ownerId,
        long generation,
        CancellationToken cancellationToken) =>
        UpdateLeaseAsync(botId, ownerId, generation, false, cancellationToken);

    public Task<TelegramPollerLeaseResult> ReleaseLeaseAsync(
        long botId,
        string ownerId,
        long generation,
        CancellationToken cancellationToken) =>
        UpdateLeaseAsync(botId, ownerId, generation, true, cancellationToken);

    public async Task<long?> GetOffsetAsync(long botId, CancellationToken cancellationToken) =>
        await db.TelegramPollerOffsets
            .AsNoTracking()
            .Where(offset => offset.BotId == botId)
            .Select(offset => (long?)offset.NextUpdateId)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<TelegramRefusalResponse>> ListRefusalsAsync(
        CancellationToken cancellationToken)
    {
        return await db.TelegramRefusals
            .AsNoTracking()
            .OrderByDescending(refusal => refusal.RefusalId)
            .Take(100)
            .Select(refusal => new TelegramRefusalResponse(
                refusal.RefusalId,
                refusal.BotId,
                refusal.ChatId,
                refusal.SenderNumericId,
                refusal.MessageId,
                refusal.Decision,
                refusal.Reason,
                refusal.OccurredAt))
            .ToListAsync(cancellationToken);
    }

    private TimeSpan LeaseDuration => options.Value.PollerLeaseDuration;

    private async Task<TelegramPollerLeaseResult> UpdateLeaseAsync(
        long botId,
        string ownerId,
        long generation,
        bool release,
        CancellationToken cancellationToken)
    {
        if (!directory.Enabled || botId != options.Value.BotId)
        {
            return new TelegramPollerLeaseResult.Unavailable();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockBotAsync(botId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lease = await LockLeaseAsync(botId, cancellationToken);
        if (lease is null
            || lease.Generation != generation
            || !string.Equals(lease.OwnerId, ownerId, StringComparison.Ordinal)
            || lease.ExpiresAt <= now)
        {
            return new TelegramPollerLeaseResult.Refused();
        }

        lease.ExpiresAt = release ? now : now + LeaseDuration;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TelegramPollerLeaseResult.Granted(lease.Generation, lease.ExpiresAt);
    }

    private async Task<TelegramPollerLeaseRecord?> LockLeaseAsync(
        long botId,
        CancellationToken cancellationToken) =>
        await db.TelegramPollerLeases
            .FromSql($"SELECT * FROM control_plane.telegram_poller_leases WHERE \"BotId\" = {botId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    private System.Threading.Tasks.Task<int> LockBotAsync(long botId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock({0})",
            [botId],
            cancellationToken);

    private async Task<long> AdvanceOffsetAsync(
        long botId,
        long observedUpdateId,
        CancellationToken cancellationToken)
    {
        var offset = await db.TelegramPollerOffsets.SingleOrDefaultAsync(
            value => value.BotId == botId,
            cancellationToken);
        if (offset is null)
        {
            offset = new TelegramPollerOffsetRecord
            {
                BotId = botId,
                NextUpdateId = checked(observedUpdateId + 1),
                HighestObservedUpdateId = observedUpdateId,
            };
            db.TelegramPollerOffsets.Add(offset);
        }
        else
        {
            offset.HighestObservedUpdateId = Math.Max(offset.HighestObservedUpdateId ?? observedUpdateId, observedUpdateId);
            var retryable = await db.TelegramRetryableUpdates
                .SingleOrDefaultAsync(
                    value => value.BotId == botId && value.UpdateId == observedUpdateId,
                    cancellationToken);
            if (retryable is not null)
            {
                db.TelegramRetryableUpdates.Remove(retryable);
            }

            var firstRetryable = await db.TelegramRetryableUpdates
                .Where(value => value.BotId == botId && value.UpdateId != observedUpdateId)
                .Select(value => (long?)value.UpdateId)
                .MinAsync(cancellationToken);
            if (firstRetryable is { } retryableUpdateId)
            {
                offset.NextUpdateId = retryableUpdateId;
            }
            else if (observedUpdateId >= offset.NextUpdateId)
            {
                offset.NextUpdateId = checked(Math.Max(offset.NextUpdateId, offset.HighestObservedUpdateId.Value + 1));
            }
        }

        return offset.NextUpdateId;
    }

    private async System.Threading.Tasks.Task<bool> PrepareRetryableAsync(
        TelegramIntakeRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockBotAsync(request.BotId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var lease = await LockLeaseAsync(request.BotId, cancellationToken);
        if (lease is null
            || lease.Generation != request.PollerGeneration
            || lease.ExpiresAt <= now)
        {
            return false;
        }

        await MarkRetryableAsync(request.BotId, request.UpdateId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async System.Threading.Tasks.Task MarkRetryableAsync(
        long botId,
        long updateId,
        CancellationToken cancellationToken)
    {
        var offset = await db.TelegramPollerOffsets.SingleOrDefaultAsync(
            value => value.BotId == botId,
            cancellationToken);
        if (offset is null)
        {
            db.TelegramPollerOffsets.Add(new TelegramPollerOffsetRecord
            {
                BotId = botId,
                NextUpdateId = updateId,
            });
        }
        else
        {
            offset.NextUpdateId = Math.Min(offset.NextUpdateId, updateId);
        }

        if (!await db.TelegramRetryableUpdates.AnyAsync(
                value => value.BotId == botId && value.UpdateId == updateId,
                cancellationToken))
        {
            db.TelegramRetryableUpdates.Add(new TelegramRetryableUpdateRecord
            {
                BotId = botId,
                UpdateId = updateId,
            });
        }
    }

    private static TelegramUpdateRecord NewUpdate(
        TelegramIntakeRequest request,
        DateTimeOffset occurredAt,
        long? taskId = null) => new()
        {
            BotId = request.BotId,
            UpdateId = request.UpdateId,
            ChatId = request.ChatId,
            SenderNumericId = request.SenderNumericId,
            PollerGeneration = request.PollerGeneration,
            MessageId = request.MessageId,
            TaskId = taskId,
            OccurredAt = occurredAt,
        };

    private static bool TryParseImplement(
        string? text,
        ITelegramDirectory directory,
        out long projectId,
        out string instruction)
    {
        projectId = 0;
        instruction = string.Empty;
        const string prefix = "/implement ";
        if (text is null || !text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = text[prefix.Length..];
        var separator = remainder.IndexOf(' ');
        if (separator <= 0 || separator == remainder.Length - 1)
        {
            return false;
        }

        var alias = remainder[..separator];
        instruction = remainder[(separator + 1)..];
        return instruction.Length > 0 && directory.TryResolveProject(alias, out projectId);
    }
}
