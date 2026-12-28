namespace Boundwright.Telegram;

/// <summary>The answer to a poller-lease request. The adapter holds the lease it was granted.</summary>
public abstract record TelegramLeaseOutcome
{
    private TelegramLeaseOutcome()
    {
    }

    public sealed record Granted(long Generation, DateTimeOffset ExpiresAt) : TelegramLeaseOutcome;

    public sealed record Refused : TelegramLeaseOutcome;

    public sealed record Unavailable : TelegramLeaseOutcome;
}
