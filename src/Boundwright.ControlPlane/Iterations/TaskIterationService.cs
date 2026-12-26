namespace Boundwright.ControlPlane.Iterations;

/// <summary>
/// The background pass that advances the dev↔review loop. The loop is one reconciler reading the iteration table:
/// this class decides when to sweep, the store owns the locked transaction, and the rules live in Contracts.
/// SPEC §5 step 9, ADR-0023.
/// </summary>
public sealed class TaskIterationService(
    IServiceScopeFactory scopeFactory,
    TaskIterationOptions options,
    TimeProvider timeProvider,
    ILogger<TaskIterationService> logger) : BackgroundService
{
    /// <summary>
    /// Runs one bounded pass and reports how many rounds it advanced. Public and separate from the loop so a test
    /// drives a single pass. A failed pass must not end the loop: the next pass retries because every step is
    /// idempotent from the iteration row.
    /// </summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return 0;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ITaskIterationStore>();
            var changed = await store.ReconcileAsync(
                timeProvider.GetUtcNow(),
                options.MaxIterationsPerPass,
                cancellationToken);

            if (changed > 0 && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Dev-review loop advanced {Count} round(s).", changed);
            }

            return changed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Dev-review loop pass failed; retrying at the next interval.");
            return 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Dev-review loop started; sweeping every {Interval} at most {MaxIterations} round(s) per pass with a cap of {MaxRounds}.",
                options.Interval,
                options.MaxIterationsPerPass,
                options.MaxRounds);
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
            logger.LogInformation("Dev-review loop stopped.");
        }
    }
}
