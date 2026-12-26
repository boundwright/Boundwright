using Boundwright.Contracts.GitHub;
using Boundwright.ControlPlane.RunObservations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The observer's loop is thin, but it must still sweep on the clock, keep sweeping after a failed pass, and pass
/// the configured bound. Those are the behaviours that make a transient GitHub failure a retry rather than a
/// permanently missing observation. SPEC §12.3, LC-06.
/// </summary>
public sealed class RunObservationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task APass_UsesTheClocksCurrentReading_AndTheConfiguredBound()
    {
        var store = new FakeObservationStore();
        await using var provider = BuildProvider(store);
        var clock = new MutableTimeProvider(Now);
        var service = CreateService(clock, provider);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, await service.RunPassAsync(CancellationToken.None));

        Assert.Equal(Now.AddMinutes(5), store.LastNow);
        Assert.Equal(7, store.LastMaxRuns);
    }

    [Fact]
    public async Task AFailingPass_DoesNotEndTheLoop()
    {
        var store = new FakeObservationStore { ThrowOnFirstPass = new InvalidOperationException("database down") };
        await using var provider = BuildProvider(store);
        var clock = new MutableTimeProvider(Now, autoAdvanceTimers: true);
        var service = CreateService(clock, provider);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(deadline.Token);
        try
        {
            while (store.Passes < 3)
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The observer did not sweep again before the test deadline.");
                }

                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.True(store.Passes >= 3);
    }

    private static RunObservationService CreateService(
        TimeProvider clock,
        IServiceProvider provider) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new RunObservationOptions { Interval = TimeSpan.FromSeconds(10), MaxRunsPerPass = 7 },
            clock,
            NullLogger<RunObservationService>.Instance);

    private static ServiceProvider BuildProvider(IRunObservationStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        return services.BuildServiceProvider();
    }

    private sealed class FakeObservationStore : IRunObservationStore
    {
        private int passes;

        public Exception? ThrowOnFirstPass { get; init; }

        public DateTimeOffset LastNow { get; private set; }

        public int LastMaxRuns { get; private set; }

        public int Passes => Volatile.Read(ref passes);

        public Task<bool> ObserveAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<int> ObservePendingAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken)
        {
            var pass = Interlocked.Increment(ref passes);
            LastNow = now;
            LastMaxRuns = maxRuns;

            if (ThrowOnFirstPass is { } exception && pass == 1)
            {
                return Task.FromException<int>(exception);
            }

            return Task.FromResult(0);
        }

        public Task<RunPullRequestState?> FindAsync(long runId, long projectId, CancellationToken cancellationToken) =>
            Task.FromResult<RunPullRequestState?>(null);
    }
}
