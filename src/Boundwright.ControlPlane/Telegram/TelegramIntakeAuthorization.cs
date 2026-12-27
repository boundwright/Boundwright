using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Projects;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// Applies [ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)'s four attribution checks in the
/// order the record fixes. The first failure decides the reason, so a request that satisfies several
/// refusal conditions still produces exactly one closed reason.
/// </summary>
/// <remarks>
/// The ownership predicate is the same <see cref="IProjectStore.FindOwnedAsync"/> ordinary task
/// creation uses through <c>ProjectIdentity</c>. There is no second ownership rule for Telegram, and
/// the repository URL and branch come from the configured binding, never from the message.
/// <para>
/// This decision is read-only. The future intake write must run the ownership reads and the task
/// insert in one transaction, so an owner change cannot land between the check and the write; this
/// slice deliberately adds no locks.
/// </para>
/// </remarks>
public sealed class TelegramIntakeAuthorization(
    ITelegramDirectory directory,
    IProjectStore projects) : ITelegramIntakeAuthorization
{
    public async Task<TelegramAuthorizationDecision> AuthorizeAsync(
        long senderNumericId,
        long chatId,
        long projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(projects);

        // Feature availability precedes attribution. A disabled host resolves nothing, and no sender
        // refusal is invented for a request that was never evaluated.
        if (!directory.Enabled)
        {
            return new TelegramAuthorizationDecision.Unavailable();
        }

        // 1. Identity: the numeric id is in the allowlist.
        if (!directory.TryResolveActor(senderNumericId, out var actorId))
        {
            return new TelegramAuthorizationDecision.Refused(TelegramRefusalReason.SenderNotAllowlisted);
        }

        // 2. Capacity to propose: the resolved actor owns at least one project. This precedes any
        // judgement of the proposal because an actor who owns nothing cannot produce one.
        if (!await projects.OwnsAnyAsync(actorId, cancellationToken))
        {
            return new TelegramAuthorizationDecision.Refused(TelegramRefusalReason.NoOwnedProject);
        }

        // 3. Ownership of the target: this is the same predicate POST /v1/projects/{id}/tasks proves.
        if (await projects.FindOwnedAsync(projectId, actorId, cancellationToken) is null)
        {
            return new TelegramAuthorizationDecision.Refused(TelegramRefusalReason.SenderDoesNotOwnProject);
        }

        // 4. The chat's binding. A project the sender owns but this chat is not bound to is this
        // refusal, never SenderDoesNotOwnProject: ownership is already proved above.
        if (!directory.TryGetBinding(chatId, projectId, out var binding))
        {
            return new TelegramAuthorizationDecision.Refused(TelegramRefusalReason.ChatProjectUnbound);
        }

        return new TelegramAuthorizationDecision.Authorized(
            actorId,
            binding.ProjectId,
            binding.RepositoryUrl,
            binding.Branch);
    }
}
