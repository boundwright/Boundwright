namespace Boundwright.Contracts.Lifecycle;

/// <summary>
/// Whether a write presented under a worker id and fencing epoch may act on a lease. SPEC §11.3
/// rejects a write from the wrong worker or a stale epoch; it is refused, never applied.
/// </summary>
public enum LeaseFence
{
    /// <summary>The caller owns this lease at the current epoch, and it has not lapsed.</summary>
    Accepted,

    /// <summary>Another worker holds the lease. A partitioned worker must not keep a run it lost.</summary>
    WrongWorker,

    /// <summary>
    /// The presented epoch is not the run's current one, so a later holder has superseded this
    /// caller. A late result from an older epoch is refused. SPEC §11.3.
    /// </summary>
    StaleEpoch,

    /// <summary>The lease expired or was released, so nothing it was held for is still in force.</summary>
    Lapsed,

    /// <summary>
    /// The run is <c>Finished</c>, so the lease grants nothing even though no row has ended it yet. Distinct from
    /// <see cref="Lapsed"/> because the two are not the same event: a finished run stopped on purpose and its release
    /// may simply not have been recorded yet, while a lapsed lease is work that stopped on its own. Both end the
    /// Worker's hold, and keeping them apart is what lets a caller report the right reason. See
    /// <see cref="Lease.CheckWrite"/> for why the run's state, not only its epoch, is part of the judgement.
    /// </summary>
    RunFinished,
}
