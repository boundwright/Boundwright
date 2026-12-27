using Boundwright.Contracts.Telegram;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The attribution decision for one Telegram intake attempt. It is deliberately independent of the
/// Telegram transport: a poller, a webhook, and a test all supply the same numeric id, chat id, and
/// proposed project, and receive the same ordered answer ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public interface ITelegramIntakeAuthorization
{
    /// <summary>
    /// Runs the four checks in order and returns the first refusal, the trusted coordinates when all
    /// four pass, or <see cref="TelegramAuthorizationDecision.Unavailable"/> when the feature is off.
    /// No task is created and no durable refusal is written here.
    /// </summary>
    Task<TelegramAuthorizationDecision> AuthorizeAsync(
        long senderNumericId,
        long chatId,
        long projectId,
        CancellationToken cancellationToken);
}
