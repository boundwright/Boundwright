namespace Boundwright.Contracts.Lifecycle;

/// <summary>
/// Why a run entered <c>Terminating</c>. Recorded on the row and on the <c>AgentTerminated</c> event so an
/// operator can tell a deadline from an operator's <c>Cancel</c> or <c>Kill</c>; the outcome says what the run
/// is worth, while this says what stopped it. SPEC §11.2, §16.5.
/// </summary>
public enum RunTerminationReason
{
    /// <summary>The run's own deadline passed, so it had to stop. SPEC §3, §16.5.</summary>
    Deadline,

    /// <summary>
    /// A <c>Finalizing</c> run exhausted its grace period without reaching <c>Finished</c>.
    /// SPEC §11.2 (<c>Finalizing --&gt; Terminating: Done / grace expired</c>).
    /// </summary>
    FinalizationGraceExpired,

    /// <summary>
    /// The leaseholder reported a terminal result while the run was still <c>Starting</c>: the attempt ended
    /// before any runtime reported it started, so the run takes the table's startup-failure edge and no
    /// <c>Running</c> phase is invented. SPEC §11.2.
    /// </summary>
    ExitedBeforeStart,
}
