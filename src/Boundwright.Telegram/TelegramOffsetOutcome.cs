namespace Boundwright.Telegram;

/// <summary>
/// The answer to a durable poller-offset read. <see cref="Read"/> carries what the Control Plane stores —
/// <see cref="Read.NextOffset"/> is <see langword="null"/> when it holds no row yet — while
/// <see cref="Failed"/> means the read did not happen. The poller backs off on <see cref="Failed"/> instead
/// of polling with no offset, which would re-read Telegram's whole retained window
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public abstract record TelegramOffsetOutcome
{
    private TelegramOffsetOutcome()
    {
    }

    public sealed record Read(long? NextOffset) : TelegramOffsetOutcome;

    public sealed record Failed : TelegramOffsetOutcome;
}
