using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram;

/// <summary>
/// The long-poll loop. It claims the durable poller lease before its first <c>getUpdates</c>, renews it
/// before every poll, resumes from the durable offset, and releases the lease on the way out. A second
/// instance that cannot claim the lease does not call Telegram at all, so it cannot provoke Telegram's
/// <c>409 Conflict</c> ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
/// <remarks>
/// Offsets move only after a terminal intake answer. A Control Plane or Telegram failure leaves the offset
/// where it was and backs off, so a transient fault cannot skip an update. The Control Plane's retryable
/// marker remains the durable record of an update that was observed but not finished
/// ([ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </remarks>
public sealed class TelegramPoller(
    ITelegramBotClient bot,
    ITelegramControlPlaneClient controlPlane,
    TelegramIntakeProcessor processor,
    TelegramNotificationProcessor notifications,
    TelegramAdapterOptions options,
    TimeProvider timeProvider,
    ILogger<TelegramPoller> logger)
{
    public async Task<TelegramPollerOutcome> RunAsync(CancellationToken cancellationToken)
    {
        var acquired = await controlPlane.AcquireLeaseAsync(cancellationToken);
        if (acquired is TelegramLeaseOutcome.Refused)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Another Telegram poller holds the lease for bot {BotId}; this instance will not poll.",
                    options.BotId);
            }

            return TelegramPollerOutcome.LeaseRefused;
        }

        if (acquired is not TelegramLeaseOutcome.Granted lease)
        {
            logger.LogWarning("The Telegram poller lease could not be acquired; backing off.");
            return TelegramPollerOutcome.Unavailable;
        }

        try
        {
            var offset = await ReadOffsetAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var renewed = await controlPlane.RenewLeaseAsync(lease.Generation, cancellationToken);
                if (renewed is TelegramLeaseOutcome.Granted current)
                {
                    lease = current;
                }
                else if (renewed is TelegramLeaseOutcome.Refused)
                {
                    logger.LogWarning(
                        "The Telegram poller lease for bot {BotId} was lost; stopping without polling again.",
                        options.BotId);
                    return TelegramPollerOutcome.LeaseLost;
                }
                else
                {
                    // The lease could not be confirmed. Polling now could race a second instance whose
                    // lease superseded this one, so back off and ask again before calling Telegram.
                    await BackoffAsync(cancellationToken);
                    continue;
                }

                var cycle = await PollOnceAsync(lease.Generation, offset, cancellationToken);
                offset = cycle.Offset;

                // Consensus notifications are independent of the update stream: draining one claimed batch per
                // cycle delivers them while the loop waits for the next update, and a send that fails is
                // recorded against its durable row rather than ending the cycle. ADR-0055.
                await notifications.DeliverAsync(cancellationToken);

                if (cycle.Fatal)
                {
                    return TelegramPollerOutcome.Fatal;
                }

                if (cycle.Stale)
                {
                    logger.LogWarning(
                        "Telegram intake refused the poller generation for bot {BotId}; stopping.",
                        options.BotId);
                    return TelegramPollerOutcome.LeaseLost;
                }

                if (cycle.Retry)
                {
                    await BackoffAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return TelegramPollerOutcome.Stopped;
        }
        finally
        {
            // Shutdown must still release the lease, so this call is not the stopping token's.
            await controlPlane.ReleaseLeaseAsync(lease.Generation, CancellationToken.None);
        }

        return TelegramPollerOutcome.Stopped;
    }

    /// <summary>
    /// The durable offset, asked for again while the Control Plane cannot answer. A failed read is not "no
    /// offset": polling with none would re-read Telegram's whole retained window, so the loop backs off the
    /// way it does for an unavailable lease renewal ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
    /// </summary>
    private async Task<long?> ReadOffsetAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await controlPlane.ReadOffsetAsync(cancellationToken);
            if (read is TelegramOffsetOutcome.Read durable)
            {
                return durable.NextOffset;
            }

            logger.LogWarning(
                "The Telegram poller offset for bot {BotId} could not be read; backing off before asking again.",
                options.BotId);
            await BackoffAsync(cancellationToken);
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private async Task<CycleResult> PollOnceAsync(
        long generation,
        long? offset,
        CancellationToken cancellationToken)
    {
        var poll = await bot.GetUpdatesAsync(offset, cancellationToken);
        if (poll is not TelegramUpdatesResult.Received received)
        {
            return new CycleResult(offset, Retry: true);
        }

        var current = offset;
        foreach (var update in received.Updates)
        {
            var result = await processor.ProcessAsync(update, generation, cancellationToken);
            if (result.NextOffset is { } next)
            {
                current = next;
            }

            switch (result.Status)
            {
                case TelegramProcessStatus.Advanced:
                    continue;
                case TelegramProcessStatus.Retry:
                    return new CycleResult(current, Retry: true);
                case TelegramProcessStatus.Stale:
                    return new CycleResult(current, Stale: true);
                case TelegramProcessStatus.Fatal:
                    return new CycleResult(current, Fatal: true);
                default:
                    throw new InvalidOperationException(
                        $"Unhandled Telegram process status {result.Status}.");
            }
        }

        return new CycleResult(current);
    }

    private Task BackoffAsync(CancellationToken cancellationToken) =>
        Task.Delay(options.ErrorBackoff, timeProvider, cancellationToken);

    private sealed record CycleResult(
        long? Offset,
        bool Retry = false,
        bool Stale = false,
        bool Fatal = false);
}
