namespace Boundwright.Contracts.Telegram;

/// <summary>
/// The result of resolving a Telegram sender and applying the four ordered attribution checks. It is a
/// closed result rather than a record with nullable members, so a caller reads the resolved coordinates
/// only after the refusal case is excluded ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public abstract record TelegramAuthorizationDecision
{
    private TelegramAuthorizationDecision()
    {
    }

    /// <summary>
    /// All four checks passed. The actor is the human the numeric id resolves to, and the repository URL
    /// and branch come from the <c>(chat, project)</c> binding rather than the message.
    /// </summary>
    public sealed record Authorized(
        string ActorId,
        long ProjectId,
        string RepositoryUrl,
        string Branch) : TelegramAuthorizationDecision;

    /// <summary>
    /// The first failing check. <see cref="Reason"/> is one of
    /// <see cref="TelegramRefusalReason.All"/>; no other value is a valid refusal.
    /// </summary>
    public sealed record Refused(string Reason) : TelegramAuthorizationDecision;

    /// <summary>
    /// The Telegram feature is disabled on this host. This is feature availability, not sender
    /// attribution, so it deliberately carries no <see cref="TelegramRefusalReason"/>: a caller must
    /// not record a sender refusal for a request that was never evaluated.
    /// </summary>
    public sealed record Unavailable : TelegramAuthorizationDecision;
}
