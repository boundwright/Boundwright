using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram;

/// <summary>
/// Hands one update to the Control Plane's intake endpoint and sends at most one reply. It replies only
/// when intake reports a creation: a replay and an unsupported message are silent, so Telegram's retry
/// cannot produce a second task or a second message
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </summary>
/// <remarks>
/// The update text is passed through as an opaque string. This class does not parse the grammar, execute
/// it, interpolate it into a shell, or treat it as a command
/// ([SPEC §11.4](../../../SPEC.md#114-message-trust)). A forwarded message's text was already dropped by
/// the parser; it is dropped again here so a future parser change cannot read it.
/// </remarks>
public sealed class TelegramIntakeProcessor(
    ITelegramControlPlaneClient controlPlane,
    ITelegramBotClient bot,
    TelegramAdapterOptions options,
    ILogger<TelegramIntakeProcessor> logger)
{
    public async Task<TelegramProcessResult> ProcessAsync(
        TelegramIncomingUpdate update,
        long generation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);

        var submission = new TelegramIntakeSubmission(
            options.BotId,
            update.SenderNumericId ?? 0,
            update.ChatId ?? 0,
            update.UpdateId,
            generation,
            update.MessageId,
            update.IsForwarded ? null : update.Text);

        var outcome = await controlPlane.SubmitAsync(submission, cancellationToken);
        return outcome switch
        {
            TelegramIntakeOutcome.Created created => await ReplyAsync(update, created, cancellationToken),
            TelegramIntakeOutcome.Replay replay => new TelegramProcessResult(
                TelegramProcessStatus.Advanced,
                replay.NextOffset),
            TelegramIntakeOutcome.Terminal terminal => new TelegramProcessResult(
                TelegramProcessStatus.Advanced,
                terminal.NextOffset),
            TelegramIntakeOutcome.StaleGeneration => new TelegramProcessResult(TelegramProcessStatus.Stale),
            TelegramIntakeOutcome.InvalidBot => new TelegramProcessResult(TelegramProcessStatus.Fatal),
            TelegramIntakeOutcome.Unavailable => new TelegramProcessResult(TelegramProcessStatus.Retry),
            _ => throw new InvalidOperationException(
                $"Unhandled Telegram intake outcome {outcome.GetType().Name}."),
        };
    }

    private async Task<TelegramProcessResult> ReplyAsync(
        TelegramIncomingUpdate update,
        TelegramIntakeOutcome.Created created,
        CancellationToken cancellationToken)
    {
        if (update.ChatId is not { } chatId)
        {
            logger.LogWarning(
                "Task {TaskId} was created but its update carried no chat to reply to.",
                created.TaskId);
            return new TelegramProcessResult(TelegramProcessStatus.Advanced, created.NextOffset);
        }

        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"Task {created.TaskId} created ({created.State}).");

        // At most one attempt. A failed reply leaves the task created and is logged; it is never retried,
        // so this host does not claim exactly-once delivery. ADR-0051.
        var sent = await bot.SendMessageAsync(chatId, text, cancellationToken);
        if (!sent)
        {
            logger.LogWarning(
                "Reply for task {TaskId} could not be sent to chat {ChatId}; the task remains created.",
                created.TaskId,
                chatId);
        }

        return new TelegramProcessResult(TelegramProcessStatus.Advanced, created.NextOffset, sent);
    }
}
