using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlaneClients;

namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// The Worker's current assignment, held in memory because it is the Worker's own current lease rather than a
/// request fact. The lease and the per-run capability the Supervisor must present are replaced together by the loop and
/// read by the control surface, so access is serialized; a request never writes here. SPEC §11.3, ADR-0045.
/// </summary>
public sealed class AssignedRunLease : IAssignedRunLease
{
    private readonly Lock gate = new();
    private WorkerLease? current;
    private string? capability;

    public WorkerLease? Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    public void Assign(WorkerLease lease, string capability)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);

        lock (gate)
        {
            current = lease;
            this.capability = capability;
        }
    }

    public bool MatchesCapability(string? presented)
    {
        lock (gate)
        {
            return current is not null
                && ControlSurfaceCapability.Matches(presented, capability ?? string.Empty);
        }
    }

    public void Clear(WorkerLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        lock (gate)
        {
            if (current is { } held && held.RunId == lease.RunId && held.LeaseId == lease.LeaseId)
            {
                current = null;
                capability = null;
            }
        }
    }

    public LeaseFence Check(long runId, long leaseId, long leaseEpoch, DateTimeOffset now)
    {
        lock (gate)
        {
            if (current is not { } held)
            {
                // No assignment is a lapsed fence, not an outage: the Supervisor learns that the Worker has nothing
                // to speak for rather than treating a transport failure as an ambiguous answer. SPEC §11.3.
                return LeaseFence.Lapsed;
            }

            if (held.RunId != runId)
            {
                return LeaseFence.WrongWorker;
            }

            // The epoch is checked before the id and before liveness: a stale holder must learn the same answer the
            // Control Plane would give, and the test that proves no request leaves the cluster depends on this being
            // the first refusal. SPEC §11.3.
            if (held.LeaseEpoch != leaseEpoch)
            {
                return LeaseFence.StaleEpoch;
            }

            if (held.LeaseId != leaseId)
            {
                return LeaseFence.WrongWorker;
            }

            return now < held.ExpiresAt ? LeaseFence.Accepted : LeaseFence.Lapsed;
        }
    }
}
