namespace Boundwright.ControlPlane.Persistence;

public sealed class TelegramRefusalRecord
{
    public long RefusalId { get; set; }
    public long BotId { get; set; }
    public long ChatId { get; set; }
    public long SenderNumericId { get; set; }
    public long? MessageId { get; set; }
    public string Decision { get; set; } = null!;
    public string Reason { get; set; } = null!;
    public DateTimeOffset OccurredAt { get; set; }
}
