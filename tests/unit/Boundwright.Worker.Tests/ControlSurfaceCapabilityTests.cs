using Boundwright.ControlPlaneClients;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The per-run capability is derived, not stored: the same held tuple and Worker credential must reproduce it after a
/// restart, while a different lease, epoch, Worker, or credential must not. That is what lets the Supervisor-only
/// capability Secret hold one value without making the Worker a second credential ledger. SPEC §11.3, ADR-0045.
/// </summary>
public sealed class ControlSurfaceCapabilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkerLease Lease(long leaseId = 10, long epoch = 3) =>
        new(leaseId, 1, epoch, Now.AddMinutes(5), AttemptId: "attempt-1");

    private static WorkerControlPlaneOptions Options(string token = "worker-secret", string workerId = "worker-a") => new()
    {
        BaseUrl = "http://control-plane.test",
        WorkerId = workerId,
        Token = token,
    };

    [Fact]
    public void TheSameLeaseAndCredential_ProduceTheSameCapability()
    {
        var first = ControlSurfaceCapability.For(Options(), Lease());
        var again = ControlSurfaceCapability.For(Options(), Lease());

        Assert.Equal(first, again);
        Assert.True(ControlSurfaceCapability.Matches(first, again));
        Assert.False(ControlSurfaceCapability.Matches(null, again));
        Assert.False(ControlSurfaceCapability.Matches("", again));
    }

    [Fact]
    public void AChangedLeaseWorkerOrCredential_ProducesADifferentCapability()
    {
        var original = ControlSurfaceCapability.For(Options(), Lease());

        Assert.NotEqual(original, ControlSurfaceCapability.For(Options(), Lease(leaseId: 11)));
        Assert.NotEqual(original, ControlSurfaceCapability.For(Options(), Lease(epoch: 4)));
        Assert.NotEqual(original, ControlSurfaceCapability.For(Options(workerId: "worker-b"), Lease()));
        Assert.NotEqual(original, ControlSurfaceCapability.For(Options(token: "rotated-secret"), Lease()));
    }

    [Fact]
    public void ACapabilityCannotBeDerivedWithoutTheWorkersCredential()
    {
        Assert.Throws<InvalidOperationException>(() => ControlSurfaceCapability.For(Options(token: " "), Lease()));
    }
}
