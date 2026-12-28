namespace Boundwright.ControlPlane.Persistence;

public sealed class TelegramPollerLeaseRecord
{
    public long BotId { get; set; }
    public string OwnerId { get; set; } = null!;
    public long Generation { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
