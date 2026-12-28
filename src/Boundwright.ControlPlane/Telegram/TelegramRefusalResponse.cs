namespace Boundwright.ControlPlane.Telegram;

public sealed record TelegramRefusalResponse(
    long RefusalId,
    long BotId,
    long ChatId,
    long SenderNumericId,
    long? MessageId,
    string Decision,
    string Reason,
    DateTimeOffset OccurredAt);
