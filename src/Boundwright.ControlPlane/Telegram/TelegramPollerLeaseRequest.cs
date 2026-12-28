namespace Boundwright.ControlPlane.Telegram;

public sealed class TelegramPollerLeaseRequest
{
    public long BotId { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public long Generation { get; set; }
}
