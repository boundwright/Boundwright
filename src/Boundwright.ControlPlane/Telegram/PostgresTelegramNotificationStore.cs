using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The outbound-notification queue in PostgreSQL. The row is written by the loop's transition, not by this
/// class; this class only hands a pending row to one delivery owner and records what that owner reported.
/// The claim is a row lock taken with <c>FOR UPDATE SKIP LOCKED</c>, so two transport instances claim
/// different rows. A claim whose report never arrives lapses and is claimed again, so the guarantee is
/// at-least-once: one message row per revision, not one delivery per message. SPEC §7, §10, ADR-0055.
/// </summary>
public sealed class PostgresTelegramNotificationStore(
    ControlPlaneDbContext db,
    TimeProvider timeProvider) : ITelegramNotificationStore
{
    /// <summary>
    /// How long a claim is exclusive before another owner may reclaim it. It must exceed one delivery
    /// attempt, so a slow send is not sent twice, and it bounds how long a crashed owner's row waits.
    /// </summary>
    public static readonly TimeSpan ClaimWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How many reported failures a row survives before it is marked <c>Failed</c>. The bound keeps a
    /// permanently refused chat from being retried on every poll forever; the reason is kept either way.
    /// </summary>
    public const int MaxDeliveryAttempts = 10;

    /// <summary>The longest reason the row keeps; a longer one is truncated at the column bound.</summary>
    private const int MaxReasonLength = 64;

    public async Task<IReadOnlyList<TelegramNotification>> ClaimAsync(
        long botId,
        string ownerId,
        int max,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);

        var now = timeProvider.GetUtcNow();
        var staleBefore = now - ClaimWindow;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // The lock is the claim: a second owner's concurrent read skips these rows rather than claiming
        // them too, and a lapsed claim becomes available without a sweeper.
        var claimedIds = await db.Database
            .SqlQuery<long>($"""
                SELECT "NotificationId" AS "Value"
                FROM control_plane.telegram_notifications
                WHERE "BotId" = {botId}
                  AND "State" = 'Pending'
                  AND ("ClaimOwner" IS NULL OR "ClaimedAt" < {staleBefore})
                ORDER BY "CreatedAt"
                LIMIT {max}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        if (claimedIds.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }

        await db.TelegramNotifications
            .Where(n => claimedIds.Contains(n.NotificationId))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(n => n.ClaimOwner, ownerId)
                    .SetProperty(n => n.ClaimedAt, now),
                cancellationToken);

        var rows = await db.TelegramNotifications
            .AsNoTracking()
            .Where(n => claimedIds.Contains(n.NotificationId))
            .OrderBy(n => n.CreatedAt)
            .ToListAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return rows.Select(ToDomain).ToList();
    }

    public async Task<TelegramNotificationDeliveryOutcome> ReportAsync(
        long notificationId,
        TelegramNotificationDeliveryRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = timeProvider.GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var row = await db.TelegramNotifications
            .AsNoTracking()
            .SingleOrDefaultAsync(n => n.NotificationId == notificationId, cancellationToken);

        if (row is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return TelegramNotificationDeliveryOutcome.Unknown;
        }

        // A row that already reached a terminal state changes nothing: the first report is the answer, and
        // rewriting it would let a late failure overwrite a confirmed send.
        if (ParseState(row.State) is not TelegramNotificationState.Pending)
        {
            await transaction.CommitAsync(cancellationToken);
            return TelegramNotificationDeliveryOutcome.Accepted;
        }

        if (row.BotId != request.BotId
            || !string.Equals(row.ClaimOwner, request.OwnerId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return TelegramNotificationDeliveryOutcome.NotClaimed;
        }

        // The write is conditional on this attempt's claim, so a concurrent report or a lapsed claim cannot
        // be recorded as if it answered this one.
        var updated = request.Sent
            ? await db.TelegramNotifications
                .Where(IsThisAttempt(notificationId, request))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(n => n.Attempts, n => n.Attempts + 1)
                        .SetProperty(n => n.ClaimOwner, (string?)null)
                        .SetProperty(n => n.ClaimedAt, (DateTimeOffset?)null)
                        .SetProperty(n => n.State, nameof(TelegramNotificationState.Sent))
                        .SetProperty(n => n.SentAt, now)
                        .SetProperty(n => n.LastError, (string?)null),
                    cancellationToken)
            : await db.TelegramNotifications
                .Where(IsThisAttempt(notificationId, request))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(n => n.Attempts, n => n.Attempts + 1)
                        .SetProperty(n => n.ClaimOwner, (string?)null)
                        .SetProperty(n => n.ClaimedAt, (DateTimeOffset?)null)
                        .SetProperty(n => n.LastError, Bound(request.Reason))
                        .SetProperty(
                            n => n.State,
                            n => n.Attempts + 1 >= MaxDeliveryAttempts
                                ? nameof(TelegramNotificationState.Failed)
                                : nameof(TelegramNotificationState.Pending)),
                    cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        if (updated > 0)
        {
            return TelegramNotificationDeliveryOutcome.Accepted;
        }

        // The claim moved between the read and the write: the row is either terminal now or held elsewhere.
        var current = await db.TelegramNotifications
            .AsNoTracking()
            .SingleOrDefaultAsync(n => n.NotificationId == notificationId, cancellationToken);
        return current is not null && ParseState(current.State) is not TelegramNotificationState.Pending
            ? TelegramNotificationDeliveryOutcome.Accepted
            : TelegramNotificationDeliveryOutcome.NotClaimed;
    }

    private static System.Linq.Expressions.Expression<Func<TelegramNotificationRecord, bool>> IsThisAttempt(
        long notificationId,
        TelegramNotificationDeliveryRequest request) =>
        n => n.NotificationId == notificationId
            && n.BotId == request.BotId
            && n.State == nameof(TelegramNotificationState.Pending)
            && n.ClaimOwner == request.OwnerId;

    private static string Bound(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "Unspecified";
        }

        var sanitized = new string(reason.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return sanitized.Length <= MaxReasonLength ? sanitized : sanitized[..MaxReasonLength];
    }

    private static TelegramNotification ToDomain(TelegramNotificationRecord row) =>
        new(
            row.NotificationId,
            row.BotId,
            row.ChatId,
            row.TaskId,
            row.RequirementsRevision,
            row.Round,
            row.PullRequestNumber,
            row.HeadSha,
            row.Message,
            ParseState(row.State),
            row.Attempts,
            row.LastError,
            row.CreatedAt,
            row.SentAt);

    private static TelegramNotificationState ParseState(string state) =>
        Enum.TryParse<TelegramNotificationState>(state, ignoreCase: false, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Unknown Telegram notification state '{state}'.");
}
