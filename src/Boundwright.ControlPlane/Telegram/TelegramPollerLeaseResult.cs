namespace Boundwright.ControlPlane.Telegram;

public abstract record TelegramPollerLeaseResult
{
    private TelegramPollerLeaseResult() { }

    public sealed record Granted(long Generation, DateTimeOffset ExpiresAt) : TelegramPollerLeaseResult;
    public sealed record Refused : TelegramPollerLeaseResult;
    public sealed record Unavailable : TelegramPollerLeaseResult;
}
