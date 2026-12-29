using Boundwright.Contracts.Telegram;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The durable outbound-notification queue the transport reads. It returns domain values, never the
/// persistence row, so a column rename is not an API change (SPEC §10, ADR-0001). ADR-0055.
/// </summary>
public interface ITelegramNotificationStore
{
    /// <summary>
    /// Claims up to <paramref name="max"/> pending notifications of one bot for <paramref name="ownerId"/>
    /// and returns them. A row held by another owner, or claimed more recently than the claim window, is
    /// not returned, so two transport instances claim different rows. A claim whose report was lost lapses and
    /// is claimed again, so delivery is at-least-once (ADR-0055).
    /// </summary>
    Task<IReadOnlyList<TelegramNotification>> ClaimAsync(
        long botId,
        string ownerId,
        int max,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records one delivery attempt against the claim it answers. A failed attempt releases the claim so
    /// the next poll retries it, until the attempt bound marks the row <c>Failed</c> with its reason.
    /// </summary>
    Task<TelegramNotificationDeliveryOutcome> ReportAsync(
        long notificationId,
        TelegramNotificationDeliveryRequest request,
        CancellationToken cancellationToken);
}
