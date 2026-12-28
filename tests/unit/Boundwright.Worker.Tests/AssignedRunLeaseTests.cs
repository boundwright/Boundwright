using Boundwright.Contracts.Lifecycle;
using Boundwright.Worker.ControlSurface;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The tuple check the control surface makes before forwarding anything. It uses the Control Plane's fence vocabulary,
/// so a stale epoch is distinguishable from a lapsed lease and from no assignment at all. SPEC §11.3, ADR-0045.
/// </summary>
public sealed class AssignedRunLeaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private const string Capability = "capability-for-the-current-lease";

    private static WorkerLease Lease(long runId = 1, long leaseId = 10, long epoch = 3, DateTimeOffset? expiresAt = null) =>
        new(leaseId, runId, epoch, expiresAt ?? Now.AddSeconds(60));

    [Fact]
    public void TheHeldTuple_IsAccepted_AndEveryOtherTupleNamesItsFence()
    {
        var assigned = new AssignedRunLease();
        assigned.Assign(Lease(), Capability);

        Assert.Equal(LeaseFence.Accepted, assigned.Check(1, 10, 3, Now));
        Assert.Equal(LeaseFence.StaleEpoch, assigned.Check(1, 10, 2, Now));
        Assert.Equal(LeaseFence.WrongWorker, assigned.Check(2, 10, 3, Now));
        Assert.Equal(LeaseFence.WrongWorker, assigned.Check(1, 11, 3, Now));
    }

    [Fact]
    public void NoAssignmentAndALapsedLease_AreLapsed_NotATransportFailure()
    {
        var assigned = new AssignedRunLease();

        // A Worker that holds nothing must say so rather than let the Supervisor read a proxy error as an outage.
        Assert.Equal(LeaseFence.Lapsed, assigned.Check(1, 10, 3, Now));

        assigned.Assign(Lease(expiresAt: Now), Capability);
        Assert.Equal(LeaseFence.Lapsed, assigned.Check(1, 10, 3, Now));
    }

    [Fact]
    public void AClearForAnOldLease_DoesNotEraseTheCurrentAssignment()
    {
        var assigned = new AssignedRunLease();
        var old = Lease(leaseId: 10, epoch: 3);
        var current = Lease(leaseId: 11, epoch: 4);

        assigned.Assign(old, "old-capability");
        assigned.Assign(current, "current-capability");
        assigned.Clear(old);

        Assert.Equal(current, assigned.Current);
        Assert.Equal(LeaseFence.Accepted, assigned.Check(1, 11, 4, Now));

        assigned.Clear(current);
        Assert.Null(assigned.Current);
    }

    [Fact]
    public void ACapabilityBelongsToExactlyTheCurrentAssignment()
    {
        var assigned = new AssignedRunLease();

        // No assignment has no capability, so a caller cannot authenticate before the Worker holds the run.
        Assert.False(assigned.MatchesCapability(Capability));

        assigned.Assign(Lease(), Capability);

        Assert.True(assigned.MatchesCapability(Capability));
        Assert.False(assigned.MatchesCapability("another-capability"));
        Assert.False(assigned.MatchesCapability(null));

        assigned.Assign(Lease(leaseId: 11, epoch: 4), "replacement-capability");

        // A renewal or replacement rotates the value; an old capability cannot speak for the new assignment.
        Assert.False(assigned.MatchesCapability(Capability));
        Assert.True(assigned.MatchesCapability("replacement-capability"));
    }
}
