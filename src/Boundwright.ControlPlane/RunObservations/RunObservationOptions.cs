namespace Boundwright.ControlPlane.RunObservations;

/// <summary>
/// How the pull-request observation pass sweeps. It is separate from the deadline reconciler because it reads an
/// external system and may legitimately be slower or be disabled independently, but it follows the same bounded
/// pass shape so one backlog cannot hold the host. SPEC §12.3, §19.1.
/// </summary>
public sealed class RunObservationOptions
{
    public const string SectionName = "ControlPlane:Observation";

    /// <summary>Whether this instance observes finished runs. Off in a test that pins a run's rows.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often a pass runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most runs one pass observes.</summary>
    public int MaxRunsPerPass { get; set; } = 100;

    /// <summary>
    /// How long an unavailable observation waits before it is attempted again. A failed read records its reason
    /// immediately; this bound only keeps a transient GitHub outage from being retried on every pass.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a successful observation stays fresh before the pass reads it again. A finished run can still be
    /// force-pushed or have its checks complete after the first read, so the row is not a one-shot snapshot.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);
}
