namespace Boundwright.Telegram;

/// <summary>One batch from <c>getUpdates</c>, or a failed poll the loop backs off from.</summary>
public abstract record TelegramUpdatesResult
{
    private TelegramUpdatesResult()
    {
    }

    public sealed record Received(IReadOnlyList<TelegramIncomingUpdate> Updates) : TelegramUpdatesResult;

    public sealed record Failed : TelegramUpdatesResult;
}
