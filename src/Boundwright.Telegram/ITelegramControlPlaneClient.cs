namespace Boundwright.Telegram;

/// <summary>
/// The Control Plane calls the adapter makes. It holds no database connection: the lease, offset, and
/// intake decision are all requests, so the adapter cannot become a second writer of the state it asks
/// for ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </summary>
public interface ITelegramControlPlaneClient
{
    Task<TelegramLeaseOutcome> AcquireLeaseAsync(CancellationToken cancellationToken);

    Task<TelegramLeaseOutcome> RenewLeaseAsync(long generation, CancellationToken cancellationToken);

    Task<TelegramLeaseOutcome> ReleaseLeaseAsync(long generation, CancellationToken cancellationToken);

    Task<TelegramOffsetOutcome> ReadOffsetAsync(CancellationToken cancellationToken);

    Task<TelegramIntakeOutcome> SubmitAsync(
        TelegramIntakeSubmission submission,
        CancellationToken cancellationToken);

    Task<TelegramNotificationOutcome> ReadNotificationsAsync(
        long botId,
        string ownerId,
        int max,
        CancellationToken cancellationToken);

    Task<TelegramNotificationReportOutcome> ReportNotificationAsync(
        long notificationId,
        TelegramNotificationDelivery delivery,
        CancellationToken cancellationToken);
}
