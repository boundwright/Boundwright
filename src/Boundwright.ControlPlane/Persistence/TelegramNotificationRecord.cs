namespace Boundwright.ControlPlane.Persistence;

/// <summary>
/// The durable outbox row for one outbound Telegram notification. It is written in the same transaction as
/// the task transition that reached consensus, so the message survives a restart between the transition and
/// the send, and it is not re-written when the reconciler runs again. SPEC §16.10, ADR-0055.
/// </summary>
public sealed class TelegramNotificationRecord
{
    public long NotificationId { get; set; }
    public long BotId { get; set; }
    public long ChatId { get; set; }
    public long TaskId { get; set; }
    public long RequirementsRevision { get; set; }
    public long Round { get; set; }
    public int PullRequestNumber { get; set; }
    public string HeadSha { get; set; } = null!;
    public string Message { get; set; } = null!;
    public string State { get; set; } = null!;
    public int Attempts { get; set; }
    public string? LastError { get; set; }

    /// <summary>
    /// The delivery owner that claimed this row, or null when no owner holds it. A claim is what keeps two
    /// transport instances from sending the same message; a lapsed claim is reclaimable by time. ADR-0055.
    /// </summary>
    public string? ClaimOwner { get; set; }

    public DateTimeOffset? ClaimedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}
