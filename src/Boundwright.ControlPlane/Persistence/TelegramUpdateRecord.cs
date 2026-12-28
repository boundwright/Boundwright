using Boundwright.Contracts.Telegram;

namespace Boundwright.ControlPlane.Persistence;

public sealed class TelegramUpdateRecord
{
    public long BotId { get; set; }
    public long UpdateId { get; set; }
    public long ChatId { get; set; }
    public long SenderNumericId { get; set; }
    public long PollerGeneration { get; set; }
    public long? MessageId { get; set; }
    public long? TaskId { get; set; }
    public TelegramUpdateStatus Status { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}
