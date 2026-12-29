namespace Boundwright.Contracts.Telegram;

/// <summary>
/// One durable outbound notification: the chat it belongs to, the exact bounded message, and the delivery
/// state that makes a send at most once per claim. The row is written in the same transaction as the task
/// transition that produced it, so a restart between the transition and the send leaves it pending rather
/// than losing it. SPEC §16.10, ADR-0055.
/// </summary>
/// <param name="NotificationId">The row this platform minted. ADR-0001, SPEC §10.</param>
/// <param name="BotId">The Telegram bot that owns the chat. An external identity, so it stays numeric-typed here.</param>
/// <param name="ChatId">The chat the task's intake came from; negative for a group.</param>
/// <param name="TaskId">The task whose consensus this describes.</param>
/// <param name="RequirementsRevision">The revision that reached consensus, so one revision sends one message.</param>
/// <param name="Round">The loop round that produced the consensus.</param>
/// <param name="PullRequestNumber">The pull request the reviewer approved.</param>
/// <param name="HeadSha">The head the approval was bound to.</param>
/// <param name="Message">The bounded text composed by <see cref="TelegramConsensusMessage"/>.</param>
/// <param name="State">The durable delivery state.</param>
/// <param name="Attempts">How many delivery attempts were reported.</param>
/// <param name="LastError">The reason the most recent attempt did not deliver, or null.</param>
/// <param name="CreatedAt">When the transition wrote the row.</param>
/// <param name="SentAt">When Telegram accepted it, or null.</param>
public sealed record TelegramNotification(
    long NotificationId,
    long BotId,
    long ChatId,
    long TaskId,
    long RequirementsRevision,
    long Round,
    int PullRequestNumber,
    string HeadSha,
    string Message,
    TelegramNotificationState State,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt);
