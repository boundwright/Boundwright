using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram;

/// <summary>
/// Delivers the Control Plane's pending consensus notifications: it claims a batch, sends each message to the
/// chat the Control Plane named, and reports the Bot API's answer so the durable row records the outcome. A
/// refused send is reported with a reason and retried on the next claim; nothing here can fail the task
/// transition, which already committed. Delivery is at-least-once: a send whose report the Control Plane never
/// recorded is repeated once its claim lapses. SPEC §16.10, ADR-0055.
/// </summary>
public sealed class TelegramNotificationProcessor(
    ITelegramControlPlaneClient controlPlane,
    ITelegramBotClient bot,
    TelegramAdapterOptions options,
    ILogger<TelegramNotificationProcessor> logger)
{
    /// <summary>How many notifications one claim returns. The Control Plane bounds it again.</summary>
    public const int BatchSize = 10;

    /// <summary>The reason recorded when the Bot API answers that it did not deliver the message.</summary>
    public const string SendRefusedReason = "BotApiRefused";

    /// <summary>The reason recorded when the Bot API call itself failed.</summary>
    public const string SendFailedReason = "SendFailed";

    /// <summary>
    /// Claims and delivers one batch and returns how many messages Telegram accepted. A Control Plane read
    /// failure sends nothing, because a claim this host cannot see is not evidence that there is no message.
    /// </summary>
    public async Task<int> DeliverAsync(CancellationToken cancellationToken)
    {
        var read = await controlPlane.ReadNotificationsAsync(
            options.BotId,
            options.PollerOwnerId,
            BatchSize,
            cancellationToken);

        if (read is not TelegramNotificationOutcome.Read pending)
        {
            logger.LogWarning(
                "Pending Telegram notifications for bot {BotId} could not be read; retrying on the next poll.",
                options.BotId);
            return 0;
        }

        var delivered = 0;
        foreach (var notification in pending.Notifications)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (await DeliverOneAsync(notification, cancellationToken))
            {
                delivered++;
            }
        }

        return delivered;
    }

    private async Task<bool> DeliverOneAsync(
        TelegramPendingNotification notification,
        CancellationToken cancellationToken)
    {
        var sent = true;
        string? reason = null;
        try
        {
            if (!await bot.SendMessageAsync(notification.ChatId, notification.Message, cancellationToken))
            {
                sent = false;
                reason = SendRefusedReason;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
#pragma warning disable S6667 // The message could carry the bot token from the request URI; only the type is logged.
            logger.LogWarning(
                "Sending notification {NotificationId} to chat {ChatId} failed with {ErrorType}.",
                notification.NotificationId,
                notification.ChatId,
                ex.GetType().Name);
#pragma warning restore S6667
            sent = false;
            reason = SendFailedReason;
        }

        var report = await controlPlane.ReportNotificationAsync(
            notification.NotificationId,
            new TelegramNotificationDelivery(
                options.BotId,
                options.PollerOwnerId,
                sent,
                reason),
            cancellationToken);

        if (report is TelegramNotificationReportOutcome.Refused)
        {
            logger.LogWarning(
                "The Control Plane did not record delivery of notification {NotificationId}; its claim will lapse.",
                notification.NotificationId);
        }

        if (!sent)
        {
            logger.LogWarning(
                "Notification {NotificationId} for chat {ChatId} was not delivered; it is retried on a later claim.",
                notification.NotificationId,
                notification.ChatId);
        }

        return sent;
    }
}
