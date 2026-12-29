namespace Boundwright.Telegram;

/// <summary>
/// One update as the adapter submits it to the Control Plane's intake endpoint. The text is opaque input:
/// it is forwarded as a string and never interpreted as a command here
/// ([SPEC §11.4](../../../SPEC.md#114-message-trust)).
/// </summary>
public sealed record TelegramIntakeSubmission(
    long BotId,
    long SenderNumericId,
    long ChatId,
    long UpdateId,
    long PollerGeneration,
    long? MessageId,
    string? Text);
