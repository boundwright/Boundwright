using Boundwright.Contracts.Telegram;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The immutable view of Telegram configuration the authorization path reads. Keeping it an interface
/// lets the authorizer be exercised without a host, and keeps it independent of any Telegram transport
/// implementation ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public interface ITelegramDirectory
{
    /// <summary>
    /// Whether the Telegram integration is enabled. A disabled directory resolves nothing, so feature
    /// availability is kept separate from the four attribution refusal reasons.
    /// </summary>
    bool Enabled { get; }

    /// <summary>The platform actor a numeric sender id resolves to, or <see langword="false"/> when it is not allowlisted.</summary>
    bool TryResolveActor(long senderNumericId, out string actorId);

    /// <summary>
    /// The project a server-configured alias names, or <see langword="false"/> for an unknown alias.
    /// Aliases are normalized and compared case-sensitively.
    /// </summary>
    bool TryResolveProject(string alias, out long projectId);

    /// <summary>The trusted repository URL and branch for this <c>(chat, project)</c> pair.</summary>
    bool TryGetBinding(
        long chatId,
        long projectId,
        [NotNullWhen(true)] out TelegramProjectBinding? binding);
}
