namespace Boundwright.Contracts.Telegram;

/// <summary>
/// The trusted, server-side repository coordinates for one <c>(chat, project)</c> pair. A message may
/// name a project candidate, but it never supplies the repository URL or branch: this binding is their
/// only source ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), SPEC §9.1, §11.4).
/// </summary>
public sealed record TelegramProjectBinding(
    long ChatId,
    long ProjectId,
    string RepositoryUrl,
    string Branch);
