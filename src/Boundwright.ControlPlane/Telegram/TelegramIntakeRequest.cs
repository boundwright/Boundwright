namespace Boundwright.ControlPlane.Telegram;

public sealed class TelegramIntakeRequest
{
    public long BotId { get; set; }
    public long SenderNumericId { get; set; }
    public long ChatId { get; set; }
    public long UpdateId { get; set; }
    public long PollerGeneration { get; set; }
    public long? MessageId { get; set; }
    public string? Text { get; set; }
}
