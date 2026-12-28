namespace Boundwright.ControlPlane.Telegram;

public abstract record TelegramIntakeResult
{
    private TelegramIntakeResult() { }

    public sealed record Created(long TaskId, long NextOffset) : TelegramIntakeResult;
    public sealed record Replay(long TaskId, long NextOffset) : TelegramIntakeResult;
    public sealed record Terminal(long NextOffset, string? Reason = null) : TelegramIntakeResult;
    public sealed record StaleGeneration : TelegramIntakeResult;
    public sealed record Unavailable : TelegramIntakeResult;
    public sealed record InvalidBot : TelegramIntakeResult;
}
