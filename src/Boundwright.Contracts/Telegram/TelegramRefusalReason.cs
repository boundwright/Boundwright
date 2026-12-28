namespace Boundwright.Contracts.Telegram;

/// <summary>
/// The closed set of reasons a Telegram sender's attribution is refused. The names are the stable
/// values a durable refusal row records, so they live in code rather than in a lookup table
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
/// <remarks>
/// A refusal is an attribution decision, not a missing capability: the bot was allowed to ask, but the
/// sender could not be attributed to an actor with authority over the named project. The order of the
/// checks is part of the contract, so a request that satisfies more than one refusal condition still
/// records exactly the first one:
/// <see cref="SenderNotAllowlisted"/>, <see cref="NoOwnedProject"/>,
/// <see cref="SenderDoesNotOwnProject"/>, <see cref="ChatProjectUnbound"/>.
/// </remarks>
public static class TelegramRefusalReason
{
    /// <summary>The numeric sender id is not in the configured allowlist.</summary>
    public const string SenderNotAllowlisted = nameof(SenderNotAllowlisted);

    /// <summary>The resolved actor owns no project at all, whatever the proposal names.</summary>
    public const string NoOwnedProject = nameof(NoOwnedProject);

    /// <summary>The named project is not one the resolved actor owns.</summary>
    public const string SenderDoesNotOwnProject = nameof(SenderDoesNotOwnProject);

    /// <summary>The actor owns the project, but this chat has no binding for it.</summary>
    public const string ChatProjectUnbound = nameof(ChatProjectUnbound);

    /// <summary>Every reason this build may record, in the order the checks are evaluated.</summary>
    public static IReadOnlyList<string> All { get; } =
        [SenderNotAllowlisted, NoOwnedProject, SenderDoesNotOwnProject, ChatProjectUnbound];
}

/// <summary>How the Control Plane resolved one Telegram delivery.</summary>
public enum TelegramUpdateStatus
{
    Terminal,
    Retryable,
}
