namespace Boundwright.Telegram;

/// <summary>
/// The result of one update's intake call. <see cref="NextOffset"/> is present only when the update is
/// terminal and the Control Plane returned the durable offset to send next.
/// </summary>
public sealed record TelegramProcessResult(
    TelegramProcessStatus Status,
    long? NextOffset = null,
    bool Replied = false);
