using Boundwright.Telegram;

namespace Boundwright.Telegram.Tests;

/// <summary>A scripted Bot API: records polls and replies, and can cancel the loop after a chosen poll.</summary>
public sealed class FakeTelegramBotClient : ITelegramBotClient
{
    public List<long?> Offsets { get; } = [];

    public Queue<TelegramUpdatesResult> Polls { get; } = new();

    public List<(long ChatId, string Text)> Replies { get; } = [];

    public bool SendSucceeds { get; set; } = true;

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
        Replies.Add((chatId, text));
        return Task.FromResult(SendSucceeds);
    }
}
