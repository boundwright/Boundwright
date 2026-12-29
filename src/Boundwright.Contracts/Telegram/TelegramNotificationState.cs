namespace Boundwright.Contracts.Telegram;

/// <summary>
/// The delivery state of one outbound Telegram notification. <see cref="Pending"/> is the state a row is
/// written in, <see cref="Sent"/> is the only state that proves the message was handed to Telegram, and
/// <see cref="Failed"/> is a terminal give-up after the bounded attempt count, recorded with a reason.
/// ADR-0055.
/// </summary>
public enum TelegramNotificationState
{
    /// <summary>Written and not yet delivered. A failed attempt leaves this state so the next poll retries.</summary>
    Pending,

    /// <summary>Telegram accepted the message. A repeat report never changes this state.</summary>
    Sent,

    /// <summary>The attempt bound was exhausted; <c>LastError</c> names why. No further attempt is made.</summary>
    Failed,
}
