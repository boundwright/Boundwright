namespace Boundwright.Telegram;

/// <summary>
/// The Control Plane's answer to a delivery report. <see cref="Refused"/> means the row was not held by this
/// owner, or was already recorded, so the transport logs it and does not retry the report. ADR-0055.
/// </summary>
public enum TelegramNotificationReportOutcome
{
    /// <summary>The attempt was recorded: sent, still pending, or abandoned at the attempt bound.</summary>
    Accepted,

    /// <summary>The Control Plane refused or could not record the report.</summary>
    Refused,
}
