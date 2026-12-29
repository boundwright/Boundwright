namespace Boundwright.Telegram;

/// <summary>
/// The answer to one outbound-notification read. A failed read is never "nothing pending": polling would then
/// drop a message whose claim belongs to this owner, so the poller reports the failure and retries.
/// ADR-0055.
/// </summary>
public abstract record TelegramNotificationOutcome
{
    private TelegramNotificationOutcome()
    {
    }

    /// <summary>The notifications this owner now holds, possibly none.</summary>
    public sealed record Read(IReadOnlyList<TelegramPendingNotification> Notifications)
        : TelegramNotificationOutcome;

    /// <summary>The Control Plane did not answer. Nothing is sent and the read is retried.</summary>
    public sealed record Failed : TelegramNotificationOutcome;
}
