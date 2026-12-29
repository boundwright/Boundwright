namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// What the transport reports about one delivery attempt. It carries the claim it is answering, so the
/// Control Plane can refuse a report from an owner that does not hold the row, and the outcome the Bot API
/// gave, with a bounded reason when the attempt did not deliver. ADR-0055.
/// </summary>
/// <param name="BotId">The bot whose chat this notification belongs to.</param>
/// <param name="OwnerId">The delivery owner that claimed the notification.</param>
/// <param name="Sent">Whether Telegram accepted the message.</param>
/// <param name="Reason">Why the attempt did not deliver, or null when it did.</param>
public sealed record TelegramNotificationDeliveryRequest(
    long BotId,
    string OwnerId,
    bool Sent,
    string? Reason);
