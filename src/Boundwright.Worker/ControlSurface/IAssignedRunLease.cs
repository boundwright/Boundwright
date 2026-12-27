using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlaneClients;

namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// The one lease the Worker currently holds, read by the control surface the assigned Supervisor calls. It is a
/// process-local view of the lease and its derived capability, not a second ledger: the Control Plane remains the
/// authority, and the Worker forwards every accepted call under this lease's credential and fence. SPEC §11.3, ADR-0045.
/// </summary>
public interface IAssignedRunLease
{
    /// <summary>The lease this Worker holds, or <see langword="null"/> when it holds none.</summary>
    WorkerLease? Current { get; }

    /// <summary>Records the lease a claim or renewal produced, with the capability the Supervisor must present.</summary>
    void Assign(WorkerLease lease, string capability);

    /// <summary>
    /// Compares a presented per-run capability with the one belonging to the current assignment. The tuple alone is not
    /// proof of possession: this is what keeps every other attempt namespace from speaking with the Worker's credential.
    /// </summary>
    bool MatchesCapability(string? presented);

    /// <summary>
    /// Forgets <paramref name="lease"/> only when it is still the current one, so a stale clear from a losing path
    /// cannot erase a newer assignment. A no-op for any other lease.
    /// </summary>
    void Clear(WorkerLease lease);

    /// <summary>
    /// Judges the tuple an assigned Supervisor presents against the lease this Worker holds. The answer is the same
    /// <see cref="LeaseFence"/> vocabulary the Control Plane uses, so a refusal is a fence decision rather than a
    /// transport error. SPEC §11.3.
    /// </summary>
    LeaseFence Check(long runId, long leaseId, long leaseEpoch, DateTimeOffset now);
}
