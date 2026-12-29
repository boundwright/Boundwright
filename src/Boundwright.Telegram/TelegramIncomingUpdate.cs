namespace Boundwright.Telegram;

/// <summary>
/// One update read from <c>getUpdates</c>, reduced to the coordinates the Control Plane's intake
/// request can carry. <see cref="Text"/> is <see langword="null"/> for a forwarded message even when the
/// update has text: the text of a forwarded message is never read
/// ([SPEC §11.4](../../../SPEC.md#114-message-trust), [§16.10](../../../SPEC.md#1610-telegram-and-ui)).
/// </summary>
public sealed record TelegramIncomingUpdate(
    long UpdateId,
    long? ChatId,
    long? SenderNumericId,
    long? MessageId,
    string? Text,
    bool IsForwarded);
