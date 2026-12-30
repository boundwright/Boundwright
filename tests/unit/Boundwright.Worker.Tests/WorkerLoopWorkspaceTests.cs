using Boundwright.Contracts.Lifecycle;
using Boundwright.Worker.ControlSurface;
using Boundwright.Worker.Workspace;
using Boundwright.Worker.Workspace.Cluster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Worker.Tests;

/// <summary>
/// Drives <see cref="WorkerLoop"/> with workspace provisioning enabled, against a scripted Control Plane and
/// cluster. The loop's job here is ordering and the fence: it provisions after a claim and before it treats the
/// run as usable, and it drops the lease when the workspace apply is fenced — the decisions issue #33 adds to
/// the loop, none of which needs a real cluster.
/// </summary>
public sealed class WorkerLoopWorkspaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkspaceOptions WorkspaceOptions() => new()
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
        ReconcileInterval = TimeSpan.FromSeconds(30),
    };

    private static WorkspaceReconciler CreateReconciler(
        FakeWorkspaceCluster cluster,
        FakeWorkspaceControlPlaneClient controlPlane,
        WorkspaceAgentOptions? agent = null)
    {
        var options = WorkspaceOptions();
        var template = new WorkspaceTemplate(options, agent ?? new WorkspaceAgentOptions());
        var provisioner = new WorkspaceProvisioner(cluster, controlPlane, TimeProvider.System, NullLogger<WorkspaceProvisioner>.Instance);
        var cleanup = new WorkspaceCleanupService(cluster, controlPlane, NullLogger<WorkspaceCleanupService>.Instance);

        return new WorkspaceReconciler(
            cluster,
            provisioner,
            cleanup,
            template,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<WorkspaceReconciler>.Instance);
    }

    private static WorkerLoop CreateLoop(
        ILeaseClient leases,
        WorkspaceReconciler workspaces,
        out AutoAdvancingTimeProvider clock,
        ICommandClient? commands = null,
        IAssignedRunLease? assignedRun = null,
        IRunFinishClient? finishes = null)
    {
        clock = new AutoAdvancingTimeProvider(Now);
        var options = new WorkerControlPlaneOptions
        {
            BaseUrl = "http://control-plane.test",
            WorkerId = "worker-a",
            Token = "token",
            PollInterval = TimeSpan.FromSeconds(10),
            HeartbeatInterval = TimeSpan.FromSeconds(15),
        };

        return new WorkerLoop(
            leases,
            commands ?? new FakeCommandClient(),
            new FakeWorkerClient(),
            options,
            clock,
            NullLogger<WorkerLoop>.Instance,
            workspaces,
            assignedRun: assignedRun,
            finishes: finishes);
    }

    private static WorkerLease Lease(long epoch = 1) =>
        new(1, 1, epoch, Now.AddSeconds(60), AttemptId: "attempt-1", TaskId: 1, RequirementsRevision: 1,
            RepositoryUrl: "https://github.com/boundwright/boundwright.git", Branch: "main",
            Instruction: "do the work", Deadline: Now.AddMinutes(90));

    private static async Task RunUntilAsync(WorkerLoop loop, Func<bool> until, bool stop = true)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await loop.StartAsync(deadline.Token);
        try
        {
            while (!until())
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The loop did not reach the expected state before the test deadline.");
                }

                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            if (stop)
            {
                await loop.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task AClaimedRun_HasItsWorkspaceProvisioned_AndRecordedBeforeAnyCommandPull()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        await RunUntilAsync(loop, () => controlPlane.Recorded.Count > 0);

        Assert.Single(cluster.Applied);
        Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), cluster.Applied[0].Namespace);
        Assert.Single(controlPlane.Recorded);
        Assert.Equal((1L, AttemptWorkspaceNames.Namespace("attempt-1")), (controlPlane.Recorded[0].LeaseEpoch, controlPlane.Recorded[0].WorkspaceId));
    }

    [Fact]
    public async Task AFailedAgentJob_IsReportedAsAFailedRun_AndStoppedBeforeTheLeaseIsReleased()
    {
        var leases = new FakeLeaseClient();
        var lease = Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) };
        leases.Enqueue(new LeaseAcquisition.Acquired(lease));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Failed("provider returned 401"),
        };
        var order = new List<string>();
        cluster.AfterStop = () => order.Add("stop");
        leases.OnCall = call => order.Add(call);
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var finishes = new FakeRunFinishClient();
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var loop = CreateLoop(
            leases,
            CreateReconciler(cluster, controlPlane, agent),
            out _,
            finishes: finishes);

        // FakeRunFinishClient answers Accepted, which is what the Control Plane really answers for a terminal Job on a
        // run still in Starting: the report takes the startup-failure edge instead of being refused (SPEC §11.2).
        await RunUntilAsync(loop, () => finishes.Reports.Count > 0);

        var report = Assert.Single(finishes.Reports);
        Assert.Equal(AgentRunOutcome.Failed, report.Outcome);
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        Assert.Single(leases.Released);
        var stop = order.IndexOf("stop");
        var release = order.IndexOf("release");
        Assert.True(stop >= 0, "the Job was never stopped");
        Assert.True(release > stop, $"release happened at {release}, stop at {stop}: {string.Join(", ", order)}");
    }

    [Fact]
    public async Task ACompletedAgentJob_IsReportedAsACompletedRun()
    {
        // The success half of the same path: a Job that completes before any start report is a completed attempt, not
        // an error. It must reach the Control Plane as Completed rather than be discarded by a 409 and a deadline (SPEC §11.2).
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) }));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Succeeded("Job completed."),
        };
        var finishes = new FakeRunFinishClient();
        var loop = CreateLoop(
            leases,
            CreateReconciler(cluster, new FakeWorkspaceControlPlaneClient()),
            out _,
            finishes: finishes);

        await RunUntilAsync(loop, () => finishes.Reports.Count > 0);

        Assert.Equal(AgentRunOutcome.Completed, Assert.Single(finishes.Reports).Outcome);
        Assert.Single(leases.Released);
    }

    [Fact]
    public async Task AFailedAgentJob_ThatCannotBeStopped_KeepsHoldingTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Failed("provider returned 401"),
        };
        cluster.StopAlwaysThrows = new InvalidOperationException("temporary delete failure");
        var finishes = new FakeRunFinishClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, new FakeWorkspaceControlPlaneClient()), out _, finishes: finishes);

        await RunUntilAsync(loop, () => finishes.Reports.Count > 0, stop: false);
        try
        {
            Assert.Empty(leases.Released);
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedAgentJob_WithUnavailableFinishReport_KeepsHoldingTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Failed("provider returned 401"),
        };
        var finishes = new FakeRunFinishClient { Result = RunFinishOutcome.Unavailable };
        var loop = CreateLoop(leases, CreateReconciler(cluster, new FakeWorkspaceControlPlaneClient()), out _, finishes: finishes);

        await RunUntilAsync(loop, () => finishes.Reports.Count > 0, stop: false);
        try
        {
            Assert.Empty(leases.Released);
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFencedFinishReport_StopsTheJobButDoesNotReleaseALeaseItNoLongerHolds()
    {
        // The Control Plane answers a finish report with 409 when the run is one this report cannot move: a run the
        // platform already ended, or a lease epoch this Worker no longer holds. Fenced means the Worker no longer holds
        // the run, so it must stop the epoch's Job but must not release a lease it does not own (SPEC §11.3, §16.8).
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) }));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Failed("provider returned 401"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var finishes = new FakeRunFinishClient { Result = RunFinishOutcome.Fenced };
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var loop = CreateLoop(
            leases,
            CreateReconciler(cluster, controlPlane, agent),
            out _,
            finishes: finishes);

        await RunUntilAsync(loop, () => cluster.Stopped.Count > 0);

        Assert.Single(finishes.Reports);
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        // The fenced path drops the hold without a release: a lease this Worker cannot prove it holds is left to expire.
        Assert.Empty(leases.Released);
    }

    [Fact]
    public async Task AFencedFinishReport_RetriesATransientStopFailureBeforeDroppingTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) }));
        var cluster = new FakeWorkspaceCluster
        {
            AgentJobStatus = WorkspaceAgentJobStatus.Failed("provider returned 401"),
        };
        cluster.StopFailures.Enqueue(new InvalidOperationException("temporary delete failure"));
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var finishes = new FakeRunFinishClient { Result = RunFinishOutcome.Fenced };
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var loop = CreateLoop(
            leases,
            CreateReconciler(cluster, controlPlane, agent),
            out _,
            finishes: finishes);

        await RunUntilAsync(loop, () => finishes.Reports.Count > 1);

        Assert.Equal(2, finishes.Reports.Count);
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        Assert.Empty(leases.Released);
    }

    [Fact]
    public async Task AnAuthorityDeniedJobRead_StopsTheWorkerInsteadOfRetrying()
    {
        // Losing `get jobs` is a refusal of this Worker's authority, not a flaky API server. It must fail closed like every
        // other cluster mutation, not hold a lease it can no longer manage. SPEC §19, ADR-0028.
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) }));
        var cluster = new FakeWorkspaceCluster
        {
            ObserveThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot get jobs"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var finishes = new FakeRunFinishClient();
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var loop = CreateLoop(
            leases,
            CreateReconciler(cluster, controlPlane, agent),
            out _,
            finishes: finishes);

        // The loop stops and shuts down, stopping the Job and releasing the lease it still holds on the way out.
        await RunUntilAsync(loop, () => leases.Released.Count > 0);

        Assert.Empty(finishes.Reports);
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
    }

    [Fact]
    public async Task TheRenderedControlSurfaceSecret_CarriesTheCapabilityTheSurfaceExpects()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = DateTimeOffset.UtcNow.AddMinutes(90) }));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var assigned = new AssignedRunLease();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane, agent), out _, assignedRun: assigned);

        await RunUntilAsync(loop, () => cluster.Applied.Count > 0);

        // The capability the Supervisor will present is the one the Worker recorded for the assignment and wrote to the
        // Supervisor-only capability Secret. It is derived, not a second ledger, and the agent container never receives
        // it. SPEC §11.3, ADR-0045.
        var capability = Assert.Single(cluster.Applied).ControlSurfaceSecret!.Capability;
        Assert.Equal(64, capability.Length);
        Assert.Equal(
            capability,
            ControlSurfaceCapability.For(
                new WorkerControlPlaneOptions
                {
                    BaseUrl = "http://control-plane.test",
                    WorkerId = "worker-a",
                    Token = "token",
                },
                Lease()));
    }

    [Fact]
    public async Task ALeaseWithoutAFutureDeadline_IsDropped_WithoutFaultingTheLoop()
    {
        // A refused render is one lease's outcome, not a host fault. The old path let the InvalidOperationException
        // escape the BackgroundService, so one stale lease stopped every Worker responsibility. SPEC §16.8, §19.
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease() with { Deadline = Now.AddMinutes(-1) }));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var agent = new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000",
            Model = "deepseek-v4.1-flash:cloud",
        };
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane, agent), out _);

        await RunUntilAsync(loop, () => leases.ClaimCount >= 2);

        Assert.Empty(cluster.Applied);
        Assert.Empty(controlPlane.Recorded);
        Assert.Empty(leases.Released);
    }

    [Fact]
    public async Task AWorkspaceApplyThatIsFenced_DropsTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        // The fence in the loop is a lease heartbeat; a fenced heartbeat after the apply means the run is
        // somebody else's, so the loop must drop it rather than keep acting on it. SPEC §11.3.
        leases.HeartbeatOutcome = LeaseCallOutcome.Fenced;

        await RunUntilAsync(loop, () => leases.ClaimCount >= 2);

        // Fenced, so the loop gave the run up and shutdown released nothing of ours.
        Assert.Empty(leases.Released);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnAuthorityDenial_StopsTheLoop_BeforeItClaimsAgain()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster
        {
            ApplyThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot create namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var order = new List<string>();
        leases.OnCall = order.Add;
        cluster.AfterStop = () => order.Add("stop");
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        // A denied provision fails the Worker closed: it must not claim again, and it must not fall back to
        // another namespace. Exactly one claim was made. The stop still happens before the release, so a
        // namespace-only or Job-create denial leaves no Pod the next holder could find. SPEC §19, ADR-0028.
        await RunUntilAsync(loop, () => leases.ClaimCount >= 1);
        await Task.Delay(50);

        Assert.Equal(1, leases.ClaimCount);
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        var stop = order.IndexOf("stop");
        var release = order.IndexOf("release");
        Assert.True(stop >= 0, "the Job was never stopped");
        Assert.True(release > stop, $"release happened at {release}, stop at {stop}: {string.Join(", ", order)}");
    }

    [Fact]
    public async Task OnShutdown_TheJobIsStoppedBeforeTheLeaseIsReleased()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var order = new List<string>();
        leases.OnCall = order.Add;
        var cluster = new FakeWorkspaceCluster
        {
            AfterStop = () => order.Add("stop"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        // Wait until the workspace is recorded, not merely until the first fence heartbeat: cancelling during the
        // apply makes the post-apply fence drop the lease, which exercises the fenced path rather than shutdown.
        await RunUntilAsync(loop, () => controlPlane.Recorded.Count > 0);

        // The stop is awaited before the release: a new holder must not be able to find the old Pod alive.
        // SPEC §16.8, §19.
        var stop = order.IndexOf("stop");
        var release = order.IndexOf("release");
        Assert.True(stop >= 0, "the Job was never stopped");
        Assert.True(release > stop, $"release happened at {release}, stop at {stop}: {string.Join(", ", order)}");
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
    }

    [Fact]
    public async Task OnShutdown_AStopThatCannotBeConfirmed_LeavesTheLeaseToExpire()
    {
        // The old behaviour logged and released anyway, handing a possibly live Pod to the next holder. A denied or
        // failed stop must keep the lease until it expires. SPEC §16.8, §19.
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster
        {
            StopThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot delete jobs"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        await RunUntilAsync(loop, () => controlPlane.Recorded.Count > 0);

        Assert.Empty(leases.Released);
    }

    [Fact]
    public async Task ALostLeaseWithAFailedStop_RetriesTheStop_AndDoesNotRelease()
    {
        // The lost-lease branch has no release, but it must not forget a Pod it failed to delete. The reconciler
        // keeps the epoch queued and the next cleanup pass retries it; a failure is never success. SPEC §16.8, §19.
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        leases.HeartbeatOutcome = LeaseCallOutcome.Fenced;
        var cluster = new FakeWorkspaceCluster { StopThrows = new TimeoutException("the Job did not disappear") };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        await RunUntilAsync(loop, () => cluster.Stopped.Count > 0);

        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        Assert.Empty(leases.Released);
    }

    [Fact]
    public async Task ALostLeaseAtTerminalState_StopsTheJobBeforeItIsForgotten()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Fenced());
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _, commands);

        await RunUntilAsync(loop, () => cluster.Stopped.Count > 0 && leases.ClaimCount >= 2);

        // A fenced pull is how a terminal run reaches this Worker: the Control Plane no longer offers the run. The old
        // epoch's Job is stopped before the hold is dropped, not left for the next holder to collide with. SPEC §11.3,
        // §16.8.
        Assert.Equal(("attempt-1", 1L), Assert.Single(cluster.Stopped));
        Assert.Empty(leases.Released);
    }
}
