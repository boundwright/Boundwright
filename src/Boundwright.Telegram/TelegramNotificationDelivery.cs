namespace Boundwright.Telegram;

/// <summary>
/// What this transport reports about one delivery attempt: the claim it answers, the Bot API's answer, and a
/// bounded reason when the message did not go out. ADR-0055.
/// </summary>
public sealed record TelegramNotificationDelivery(
    long BotId,
    string OwnerId,
    bool Sent,
    string? Reason);
