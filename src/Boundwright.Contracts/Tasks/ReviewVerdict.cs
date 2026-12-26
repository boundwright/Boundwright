namespace Boundwright.Contracts.Tasks;

/// <summary>
/// The review verdict a round reached. It is stored on the iteration row rather than remembered in the process,
/// so a Control Plane restart resumes the same round. SPEC §5 steps 7–9.
/// </summary>
public enum ReviewVerdict
{
    /// <summary>The reviewer approved the reviewed head SHA, provided the required check is green. SPEC §5 step 7.</summary>
    Approved,

    /// <summary>The reviewer requested changes, so the next round is a developer run. SPEC §5 step 9.</summary>
    ChangesRequested,
}

/// <summary>
/// Why a round stopped without reaching a verdict. The only terminal outcome today is the round cap, which leaves
/// the task in <see cref="TaskState.Review"/> and starts nothing. SPEC §5 step 9.
/// </summary>
public enum TaskIterationOutcome
{
    /// <summary>The configured round cap was reached; the task remains in review and no further run is created.</summary>
    RoundCapReached,
}
