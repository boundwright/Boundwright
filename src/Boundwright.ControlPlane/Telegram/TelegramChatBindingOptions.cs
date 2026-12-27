namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// One trusted <c>(chat, project)</c> binding. The pair is the key, not the chat alone: one chat may
/// hold several bindings, and a group chat whose members own different projects stays usable. This is
/// the only source of the repository URL and branch a Telegram-created task revision may carry
/// ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md), SPEC §9.1, §11.4).
/// </summary>
public sealed class TelegramChatBindingOptions
{
    /// <summary>The Telegram chat id. Group and channel ids are negative, so zero is the only invalid value.</summary>
    public long ChatId { get; set; }

    /// <summary>The platform project this chat may file into.</summary>
    public long ProjectId { get; set; }

    /// <summary>The repository URL the binding supplies. It is never read from a message.</summary>
    public string? RepositoryUrl { get; set; }

    /// <summary>The branch the binding supplies. It is never read from a message.</summary>
    public string? Branch { get; set; }
}
