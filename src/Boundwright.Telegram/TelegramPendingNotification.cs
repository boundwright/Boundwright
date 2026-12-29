namespace Boundwright.Telegram;

/// <summary>
/// One notification the Control Plane already composed and claimed for this transport. The message is opaque
/// to this host: it relays exactly the bounded text it was handed. ADR-0055.
/// </summary>
public sealed record TelegramPendingNotification(long NotificationId, long ChatId, string Message);
