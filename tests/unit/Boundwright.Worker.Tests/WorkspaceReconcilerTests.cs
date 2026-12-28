using Boundwright.Contracts.Lifecycle;
using Boundwright.Worker.ControlPlane;
using Boundwright.Worker.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The reconcile decisions: a claim provisions once and converges on a second pass, a lost lease stops before
/// the record, an RBAC denial fails closed, and cleanup moves <c>InProgress → Succeeded</c> with a retry path
/// that leaves the outcome alone. None of it needs a cluster (issue #33).
/// </summary>
public sealed class WorkspaceReconcilerTests
{
    private static WorkspaceOptions Options() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        EgressProxy = new WorkspaceEgressProxyOptions
        {
            Namespace = "platform",
            Port = 3128,
            Url = "http://boundwright-egress.platform.svc.cluster.local:3128",
        },
        Gateway = new WorkspaceGatewayOptions
        {
            Namespace = "llm-gateway",
            Port = 8080,
            BaseUrl = "http://llm-gateway.llm-gateway.svc.cluster.local:8080/v1",
        },
        MaxCleanupPerPass = 1,
    };

    private static WorkspaceReconciler CreateReconciler(
        FakeWorkspaceCluster cluster,
        FakeWorkspaceControlPlaneClient controlPlane,
        TimeSpan? stopTimeout = null,
        int? maxCleanupPerPass = null)
    {
        var options = Options();
        if (stopTimeout is { } timeout)
        {
            options.StopTimeout = timeout;
        }

        if (maxCleanupPerPass is { } max)
        {
            options.MaxCleanupPerPass = max;
        }

        var template = new WorkspaceTemplate(options, new WorkspaceAgentOptions());
        var provisioner = new WorkspaceProvisioner(
            cluster,
            controlPlane,
            TimeProvider.System,
            NullLogger<WorkspaceProvisioner>.Instance);
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        return new WorkspaceReconciler(
            cluster,
            provisioner,
            cleanup,
            template,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<WorkspaceReconciler>.Instance);
    }

    private static WorkspaceFence Held() => _ => Task.FromResult(true);

    private static WorkerLease Lease(long epoch = 1) =>
        new(1, 1, epoch, DateTimeOffset.UtcNow.AddSeconds(60), AttemptId: "attempt-1");

    [Fact]
    public async Task AClaimedRun_ProvisionsOnce_AndASecondPassConvergesWithoutReapplying()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);
        var lease = Lease();

        var first = await reconciler.EnsureAsync(lease, Held(), CancellationToken.None);
        var second = await reconciler.EnsureAsync(lease, Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(first);
        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(second);

        // Exactly one namespace apply, one record: a second pass at the same epoch converges rather than creating
        // a second namespace. SPEC §16.8.
        Assert.Single(cluster.Applied);
        Assert.Single(controlPlane.Recorded);
    }

    [Fact]
    public async Task AReClaimAtAHigherEpoch_ReappliesTheSameDeterministicNamespace()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        await reconciler.EnsureAsync(Lease(epoch: 1), Held(), CancellationToken.None);
        await reconciler.EnsureAsync(Lease(epoch: 2), Held(), CancellationToken.None);

        // A restart at a higher epoch re-applies — an in-memory marker cannot be trusted across a restart — but
        // it is the same namespace, so nothing is duplicated. SPEC §11.3, §16.8.
        Assert.Equal(2, cluster.Applied.Count);
        Assert.All(cluster.Applied, state => Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), state.Namespace));
        Assert.Equal([1L, 2L], controlPlane.Recorded.Select(r => r.LeaseEpoch));
    }

    [Fact]
    public async Task ALeaseLostBetweenApplyAndRecord_StopsBeforeRecordingAnything()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        // The fence says "held" before the apply and "lost" after it, which is the window a superseded worker
        // must not record through. The namespace exists, but it is the new holder's to reconcile. SPEC §11.3.
        var calls = 0;
        WorkspaceFence fence = _ => Task.FromResult(Interlocked.Increment(ref calls) == 1);

        var outcome = await reconciler.EnsureAsync(Lease(), fence, CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Fenced>(outcome);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AFencedClaim_CreatesNothing_ForTheNewHoldersEpoch()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), _ => Task.FromResult(false), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Fenced>(outcome);
        Assert.Empty(cluster.Applied);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnUnrecordedWorkspace_KeepsTheLeaseSoTheNextPassRecordsIt()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient { RecordSucceeds = false };
        var reconciler = CreateReconciler(cluster, controlPlane);

        var first = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);
        Assert.IsType<WorkspaceProvisionOutcome.Unrecorded>(first);

        // The record lands on the next pass; the namespace was not created a second time because it already
        // converges. SPEC §16.8.
        controlPlane.RecordSucceeds = true;
        var second = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(second);

        // The first pass applied the namespace but did not record it, so the second pass re-applies the same
        // desired state (a converging no-op in the cluster) and records it. Nothing was duplicated.
        Assert.Equal(2, cluster.Applied.Count);
        Assert.All(cluster.Applied, state => Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), state.Namespace));
        Assert.Single(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnRbacDenial_FailsClosed_RatherThanFallingBack()
    {
        var cluster = new FakeWorkspaceCluster
        {
            ApplyThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot create namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.AuthorityDenied>(outcome);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task ATransientFailure_IsRetried_NotTreatedAsFenced()
    {
        var cluster = new FakeWorkspaceCluster { ApplyThrows = new HttpRequestException("api unreachable") };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Retry>(outcome);
        Assert.Empty(cluster.Applied);
    }

    [Fact]
    public async Task StoppingAnAttempt_DeletesTheJobAndSecretForThatEpoch()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        await reconciler.StopAsync(Lease(epoch: 4), CancellationToken.None);

        Assert.Equal(("attempt-1", 4L), Assert.Single(cluster.Stopped));
    }

    [Fact]
    public async Task AFailedStop_IsRetriedOnALaterPass_AndIsNotReportedAsStopped()
    {
        // A timeout or API failure must not be swallowed into success: the caller releases a lease only on Stopped,
        // and a later idle pass retries the same epoch independently of a terminal run record.
        var cluster = new FakeWorkspaceCluster { StopThrows = new TimeoutException("the API server did not answer") };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);
        var lease = Lease();

        Assert.Equal(WorkspaceStopResult.Failed, await reconciler.StopAsync(lease, CancellationToken.None));
        Assert.Empty(cluster.Stopped);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));

        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
    }

    [Fact]
    public async Task RetryingStops_IsBoundedPerPass()
    {
        // Two failed stops, one retry per pass: the second stays queued instead of blocking the loop on every timeout.
        var cluster = new FakeWorkspaceCluster();
        cluster.StopFailures.Enqueue(new TimeoutException("first"));
        cluster.StopFailures.Enqueue(new TimeoutException("second"));
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        await reconciler.StopAsync(Lease(epoch: 1), CancellationToken.None);
        await reconciler.StopAsync(Lease(epoch: 2), CancellationToken.None);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));
        Assert.Single(cluster.Stopped);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));
        Assert.Equal([1L, 2L], cluster.Stopped.Select(stop => stop.LeaseEpoch).Order());
    }

    [Fact]
    public async Task RetryingStops_StopsAtThePassTimeBudget()
    {
        // Two queued stops each need 400 ms against a 500 ms pass budget: the first completes, the second is
        // cancelled at the boundary and stays queued, so the pass cannot overshoot by a whole StopTimeout. The count
        // bound must be above one, otherwise it alone ends the pass and the budget is never reached.
        //
        // 400 of 500 left only 100 ms of slack, which a shared CI runner spent on its own scheduling: the first stop
        // overran the budget and nothing completed, so the test failed on CI while passing in a loop locally. 300 of
        // 600 leaves the same margin over one stop's delay with 200 ms of headroom, and one stop still fits while two
        // cannot — the property the test is about, not the runner's speed.
        var cluster = new FakeWorkspaceCluster { StopDelay = TimeSpan.FromMilliseconds(300) };
        cluster.StopFailures.Enqueue(new TimeoutException("first"));
        cluster.StopFailures.Enqueue(new TimeoutException("second"));
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(
            cluster,
            controlPlane,
            TimeSpan.FromMilliseconds(600),
            maxCleanupPerPass: 10);

        await reconciler.StopAsync(Lease(epoch: 1), CancellationToken.None);
        await reconciler.StopAsync(Lease(epoch: 2), CancellationToken.None);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));
        Assert.Single(cluster.Stopped);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));
        Assert.Equal(2, cluster.Stopped.Count);
    }

    [Fact]
    public async Task ADeniedStop_IsReportedAsAuthorityDenied_AndIsRetried()
    {
        // An RBAC refusal is not a transient failure: the caller must stop taking new work, not release the lease
        // and not treat the Pod as gone. The retry keeps the same epoch queued. ADR-0028, SPEC §19.
        var cluster = new FakeWorkspaceCluster
        {
            StopThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot delete jobs"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);
        var lease = Lease();

        Assert.Equal(WorkspaceStopResult.AuthorityDenied, await reconciler.StopAsync(lease, CancellationToken.None));
        Assert.Empty(cluster.Stopped);

        Assert.False(await reconciler.RetryStopsAsync(CancellationToken.None));

        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
    }

    [Fact]
    public async Task Cleanup_StopsTheJobBeforeDeletingItsNamespace()
    {
        var cluster = new FakeWorkspaceCluster();
        cluster.AfterStop = () => Assert.Empty(cluster.Deleted);
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        Assert.Equal(1, reclaimed);
        Assert.Equal(("attempt-1", 2L), Assert.Single(cluster.Stopped));
        Assert.Equal(["ws-attempt-1"], cluster.Deleted);
    }

    [Fact]
    public async Task Cleanup_DeletesThenReportsInProgressThenSucceeded()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        Assert.Equal(1, reclaimed);
        Assert.Equal(["ws-attempt-1"], cluster.Deleted);
        Assert.Equal(
            [CleanupStatus.InProgress, CleanupStatus.Succeeded],
            controlPlane.Reports.Select(r => r.Status));
    }

    [Fact]
    public async Task AFailedDelete_LeavesTheRunFailed_AndRetriesNextPassWithoutTouchingTheOutcome()
    {
        var cluster = new FakeWorkspaceCluster
        {
            DeleteThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot delete namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        Assert.Equal(0, reclaimed);
        Assert.Equal(
            [CleanupStatus.InProgress, CleanupStatus.Failed],
            controlPlane.Reports.Select(r => r.Status));

        // The run was never marked Succeeded, so it stays a cleanup candidate; the next pass retries it. The
        // cleanup report carries no outcome, so the run's Outcome cannot be changed by a reclaim. LC-13.
        Assert.DoesNotContain(controlPlane.Reports, r => r.Status == CleanupStatus.Succeeded);
    }

    [Fact]
    public async Task ACleanupStopThatTimesOut_LeavesTheRunFailedAndRetries()
    {
        var cluster = new FakeWorkspaceCluster
        {
            StopThrows = new TimeoutException("the attempt Job did not disappear before the stop timeout"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        // The status is Failed, not InProgress: the stop was attempted and did not complete, and the next pass
        // must retry it rather than reporting a namespace deletion that never happened. SPEC §16.8, LC-13.
        Assert.Equal(0, reclaimed);
        Assert.Equal(
            [CleanupStatus.InProgress, CleanupStatus.Failed],
            controlPlane.Reports.Select(r => r.Status));
        Assert.Empty(cluster.Deleted);
    }

    [Fact]
    public async Task Cleanup_IsBoundedPerPass()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        for (var i = 0; i < 5; i++)
        {
            controlPlane.Pending.Add(new WorkspaceCleanupWork(i, $"attempt-{i}", $"ws-attempt-{i}", 1));
        }

        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(2, CancellationToken.None);

        Assert.Equal(2, reclaimed);
        Assert.Equal(2, cluster.Deleted.Count);
    }
}
