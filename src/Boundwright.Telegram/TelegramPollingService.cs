using Microsoft.Extensions.Hosting;

namespace Boundwright.Telegram;

/// <summary>
/// Runs the long-poll loop for the lifetime of the host. A lost or refused lease ends the loop instead of
/// provoking Telegram's single-consumer conflict; an unreachable Control Plane is retried after the
/// configured backoff rather than spinning. SPEC §7, [ADR-0051](../../../docs/adr/0051-telegram-adapter.md).
/// </summary>
public sealed class TelegramPollingService(
    TelegramPoller poller,
    TelegramAdapterOptions options,
    TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = await poller.RunAsync(stoppingToken);
            if (outcome is not TelegramPollerOutcome.Unavailable)
            {
                return;
            }

            try
            {
                await Task.Delay(options.ErrorBackoff, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
