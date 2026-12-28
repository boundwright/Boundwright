namespace Boundwright.Telegram;

/// <summary>
/// The Control Plane's intake verdict for one update. Only <see cref="Created"/> sends a reply;
/// <see cref="Replay"/> and <see cref="Terminal"/> consume the replay marker or an unsupported message
/// silently, which is what makes a Telegram retry produce at most one task and at most one reply
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </summary>
public abstract record TelegramIntakeOutcome
{
    private TelegramIntakeOutcome()
    {
    }

    public sealed record Created(long TaskId, string State, long NextOffset) : TelegramIntakeOutcome;

    public sealed record Replay(long TaskId, long NextOffset) : TelegramIntakeOutcome;

    public sealed record Terminal(long NextOffset) : TelegramIntakeOutcome;

    public sealed record StaleGeneration : TelegramIntakeOutcome;

    public sealed record Unavailable : TelegramIntakeOutcome;

    public sealed record InvalidBot : TelegramIntakeOutcome;
}
