namespace Boundwright.ControlPlane.RunObservations;

/// <summary>
/// The background pass that reads finished runs' branches from GitHub. It is deliberately thin: the store owns the
/// query, the external read, and the locked write, while this class decides when to sweep and keeps sweeping after a
/// failed pass. SPEC §11.4, §12.3, LC-06.
/// </summary>
public sealed class RunObservationService(
    IServiceScopeFactory scopeFactory,
    RunObservationOptions options,
    TimeProvider timeProvider,
    ILogger<RunObservationService> logger) : BackgroundService
{
    /// <summary>
    /// Runs one sweep and reports how many observations changed. Public and separate from the loop so a test drives
    /// a single pass, and a failed pass must not end the loop: the next pass retries because the candidate query is
    /// idempotent.
    /// </summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IRunObservationStore>();
            var changed = await store.ObservePendingAsync(
                timeProvider.GetUtcNow(),
                options.MaxRunsPerPass,
                cancellationToken);

            if (changed > 0 && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Pull-request observer recorded {Count} observation(s).", changed);
            }

            return changed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Pull-request observation pass failed; retrying at the next interval.");
            return 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Pull-request observer started; sweeping every {Interval} at most {MaxRuns} runs per pass.",
                options.Interval,
                options.MaxRunsPerPass);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunPassAsync(stoppingToken);

            try
            {
                await Task.Delay(options.Interval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Pull-request observer stopped.");
        }
    }
}
