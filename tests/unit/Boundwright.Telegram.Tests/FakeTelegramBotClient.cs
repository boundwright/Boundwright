using Boundwright.Telegram;

namespace Boundwright.Telegram.Tests;

/// <summary>A scripted Bot API: records polls and replies, and can cancel the loop after a chosen poll.</summary>
public sealed class FakeTelegramBotClient : ITelegramBotClient
{
    public List<long?> Offsets { get; } = [];

    public Queue<TelegramUpdatesResult> Polls { get; } = new();

    public List<(long ChatId, string Text)> Replies { get; } = [];

    public bool SendSucceeds { get; set; } = true;

    /// <summary>An exception the Bot API call throws instead of answering, or null.</summary>
    public Exception? SendThrows { get; set; }

    public int StopAfterPolls { get; set; } = int.MaxValue;

    public CancellationTokenSource? Cancellation { get; set; }

    public Task<TelegramUpdatesResult> GetUpdatesAsync(
        long? offset,
        CancellationToken cancellationToken)
    {
        Offsets.Add(offset);
        var result = Polls.Count > 0 ? Polls.Dequeue() : new TelegramUpdatesResult.Received([]);
        if (Offsets.Count >= StopAfterPolls)
        {
            Cancellation?.Cancel();
        }

        return Task.FromResult(result);
    }

    public Task<bool> SendMessageAsync(
        long chatId,
        string text,
        CancellationToken cancellationToken)
    {
        if (SendThrows is { } failure)
        {
            return Task.FromException<bool>(failure);
        }

        Replies.Add((chatId, text));
        return Task.FromResult(SendSucceeds);
    }
}
