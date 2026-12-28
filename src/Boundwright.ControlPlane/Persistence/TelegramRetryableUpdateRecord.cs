namespace Boundwright.ControlPlane.Persistence;

public sealed class TelegramRetryableUpdateRecord
{
    public long BotId { get; set; }
    public long UpdateId { get; set; }
}
