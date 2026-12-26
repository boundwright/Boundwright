namespace Boundwright.Contracts.Tasks;

/// <summary>
/// Why a round stopped without reaching a verdict. A terminal outcome leaves the task in
/// <see cref="TaskState.Review"/> and starts no further run. SPEC §5 step 9.
/// </summary>
public enum TaskIterationOutcome
{
    /// <summary>The configured round cap was reached; the task remains in review and no further run is created.</summary>
    RoundCapReached,

    /// <summary>A newer requirements revision was appended, so this round no longer executes the task's current ask.</summary>
    Superseded,

    /// <summary>GitHub refused the review read in a way that retrying cannot change.</summary>
    ReviewUnavailable,

    /// <summary>The reviewer finished, then the pull-request head moved, so its verdict is stale and no run follows.</summary>
    StaleReview,
}
