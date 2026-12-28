namespace Boundwright.ControlPlane.Persistence;

public sealed class TelegramPollerOffsetRecord
{
    public long BotId { get; set; }
    public long NextUpdateId { get; set; }
}
