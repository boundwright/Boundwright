namespace Boundwright.ControlPlane.Iterations;

/// <summary>
/// How the dev↔review loop sweeps and where it stops. The round cap is configuration because it is an operator
/// policy, not a property of a task; the lifetime and pass bounds exist for the same reason every other background
/// pass has them. SPEC §5 step 9, §19.1.
/// </summary>
public sealed class TaskIterationOptions
{
    public const string SectionName = "ControlPlane:Loop";

    /// <summary>Whether this instance advances rounds. Off in a test that pins task and run rows.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often a pass runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most rounds one pass advances.</summary>
    public int MaxIterationsPerPass { get; set; } = 100;

    /// <summary>
    /// The most developer rounds a single requirements revision may execute. When a round would exceed it, the
    /// loop records <see cref="Boundwright.Contracts.Tasks.TaskIterationOutcome.RoundCapReached"/>, leaves the
    /// task in Review, and starts nothing. SPEC §5 step 9.
    /// </summary>
    public int MaxRounds { get; set; } = 3;

    /// <summary>
    /// The lifetime assigned to a loop-created developer or reviewer run. Every attempt has a bounded lifetime,
    /// and the run's own deadline reconciler still ends it if it overruns. SPEC §3.
    /// </summary>
    public TimeSpan RunLifetime { get; set; } = TimeSpan.FromMinutes(90);
}
