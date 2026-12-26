using Boundwright.ControlPlane.Events;
using Boundwright.ControlPlane.GitHub;
using Boundwright.ControlPlane.Iterations;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.Reconciliation;
using Boundwright.ControlPlane.RunObservations;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane;

/// <summary>
/// The Control Plane's background passes: the event-retention sweep, the run deadline reconciler, the
/// pull-request observer, and the dev↔review loop. They are one extension because an operator enables, disables,
/// and tunes each in its own configuration section, and because the options validation belongs with the service
/// it guards. SPEC §19, §12.3, ADR-0027, ADR-0042, ADR-0049.
/// </summary>
internal static class BackgroundSweepRegistration
{
    public static WebApplicationBuilder AddBackgroundSweeps(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The event log would otherwise grow without bound. The sweep is policy-driven, bounded per pass, and
        // safe with two instances because it locks candidate rows with SKIP LOCKED. SPEC §19, ADR-0042.
        builder.Services
            .AddOptions<EventRetentionOptions>()
            .Bind(builder.Configuration.GetSection(EventRetentionOptions.SectionName))
            .Validate(
                static options => options.Window > TimeSpan.Zero && options.Interval > TimeSpan.Zero && options.MaxEventsPerPass > 0,
                "ControlPlane:EventRetention needs a positive Window, Interval, and MaxEventsPerPass, or a sweep could delete nothing or never stop.")
            .Validate(
                static options => options.ExemptEventTypes is { } exempt
                    && exempt.All(static type => !string.IsNullOrWhiteSpace(type)),
                "ControlPlane:EventRetention:ExemptEventTypes cannot be null or contain a blank event name.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<EventRetentionOptions>>().Value);
        builder.Services.AddScoped<IEventRetentionStore, PostgresEventRetentionStore>();
        if (builder.Configuration.GetValue($"{EventRetentionOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<EventRetentionService>();
        }

        // The deadline reconciler: enforces every run's absolute deadline, drives a stopped run to Finished,
        // and records its cleanup. It is the background pass SPEC §3 ("every attempt has a bounded lifetime")
        // needs, without which a run that reaches Terminating sits there forever. SPEC §11.2, §16.5, ADR-0027.
        builder.Services
            .AddOptions<ReconcilerOptions>()
            .Bind(builder.Configuration.GetSection(ReconcilerOptions.SectionName))
            .Validate(
                static options => options.Interval > TimeSpan.Zero && options.MaxRunsPerPass > 0,
                "ControlPlane:Reconciler needs a positive Interval and MaxRunsPerPass, or the deadline would never be enforced.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<ReconcilerOptions>>().Value);
        builder.Services.AddScoped<IRunReconcilerStore>(static sp => new PostgresRunReconcilerStore(
            sp.GetRequiredService<ControlPlaneDbContext>(),
            sp.GetRequiredService<ILifecycleGatewayClient>(),
            sp.GetRequiredService<IGitHubCredentialClient>(),
            sp.GetRequiredService<ILogger<PostgresRunReconcilerStore>>()));
        if (builder.Configuration.GetValue($"{ReconcilerOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<RunReconcilerService>();
        }

        // The pull-request observer reads what a finished run actually produced. It is a separate pass because it
        // calls GitHub rather than the database alone, and its result is the platform's observation, not an agent's
        // claim; it never advances a run. SPEC §11.4, §12.3, LC-06.
        builder.Services
            .AddOptions<RunObservationOptions>()
            .Bind(builder.Configuration.GetSection(RunObservationOptions.SectionName))
            .Validate(
                static options => options.Interval > TimeSpan.Zero
                    && options.MaxRunsPerPass > 0
                    && options.RetryInterval > TimeSpan.Zero
                    && options.RefreshInterval > TimeSpan.Zero,
                "ControlPlane:Observation needs a positive Interval, MaxRunsPerPass, RetryInterval, and RefreshInterval, or a branch would never be observed or refreshed.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<RunObservationOptions>>().Value);
        builder.Services.AddScoped<IRunObservationStore>(static sp => new PostgresRunObservationStore(
            sp.GetRequiredService<ControlPlaneDbContext>(),
            sp.GetRequiredService<Boundwright.Integrations.IGitHubRepositoryClient>(),
            sp.GetRequiredService<RunObservationOptions>(),
            sp.GetRequiredService<ILogger<PostgresRunObservationStore>>()));
        if (builder.Configuration.GetValue($"{RunObservationOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<RunObservationService>();
        }

        // The dev↔review loop: one reconciler reading task_iterations. It starts a reviewer at the observed head
        // SHA, reads the verdict bound to that SHA, and starts the next developer round until consensus or the
        // configured cap. It is separate from the deadline reconciler because its unit of work is a round, not a
        // run, and because the cap is operator policy. SPEC §5 step 9, ADR-0049.
        builder.Services
            .AddOptions<TaskIterationOptions>()
            .Bind(builder.Configuration.GetSection(TaskIterationOptions.SectionName))
            .Validate(
                static options => options.Interval > TimeSpan.Zero
                    && options.MaxIterationsPerPass > 0
                    && options.MaxRounds > 0
                    && options.RunLifetime > TimeSpan.Zero,
                "ControlPlane:Loop needs a positive Interval, MaxIterationsPerPass, MaxRounds, and RunLifetime, or the loop could spin, stop immediately, or create an already-expired run.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<TaskIterationOptions>>().Value);
        builder.Services.AddScoped<ITaskIterationStore>(static sp => new PostgresTaskIterationStore(
            sp.GetRequiredService<ControlPlaneDbContext>(),
            sp.GetRequiredService<IRunObservationStore>(),
            sp.GetRequiredService<Boundwright.Integrations.IGitHubRepositoryClient>(),
            sp.GetRequiredService<TaskIterationOptions>(),
            sp.GetRequiredService<ILogger<PostgresTaskIterationStore>>()));
        if (builder.Configuration.GetValue($"{TaskIterationOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<TaskIterationService>();
        }

        return builder;
    }
}
