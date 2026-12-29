namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The answer to one delivery report. A repeat report of an already-delivered row is
/// <see cref="Accepted"/> too, because the caller's work is done either way. ADR-0055.
/// </summary>
public enum TelegramNotificationDeliveryOutcome
{
    /// <summary>The row was recorded: it is now <c>Sent</c>, still pending, or abandoned at the attempt bound.</summary>
    Accepted,

    /// <summary>No such notification exists.</summary>
    Unknown,

    /// <summary>The row is held by another owner, or the bot does not own it; nothing was written.</summary>
    NotClaimed,
}
