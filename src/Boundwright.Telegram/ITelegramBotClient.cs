namespace Boundwright.Telegram;

/// <summary>
/// The Bot API calls this host makes. The bot token is a constructor concern of the implementation, not
/// a parameter, so no caller can accidentally put it in a log line or a Control Plane request.
/// [ADR-0051](../../../docs/adr/0051-telegram-adapter.md).
/// </summary>
public interface ITelegramBotClient
{
    Task<TelegramUpdatesResult> GetUpdatesAsync(long? offset, CancellationToken cancellationToken);

    Task<bool> SendMessageAsync(long chatId, string text, CancellationToken cancellationToken);
}
