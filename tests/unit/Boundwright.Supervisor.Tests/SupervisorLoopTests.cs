using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// Drives <see cref="SupervisorLoop"/> against a scripted Worker and Control Plane. The loop's decisions here — start
/// the adapter for the assigned run, report running through the Worker, hand every command to the adapter, report its
/// answer, and drop a run whose report is fenced — are what issue #123 is accountable for, and none of them needs a real
/// Control Plane. SPEC §11.2, §16.4, §16.7, ADR-0045.
/// </summary>
public sealed class SupervisorLoopTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static SupervisorControlSurfaceOptions Options(TimeSpan? heartbeatInterval = null) => new()
    {
        BaseUrl = "http://worker.test",
        Capability = "control-capability",
        PollInterval = TimeSpan.FromSeconds(10),
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(15),
    };

    private static WorkerLease Lease() =>
        new(1, 1, 3, Now.AddSeconds(60), AttemptId: "attempt-1", TaskId: 1);

    [Fact]
    public async Task AnAssignedRun_StartsTheAdapter_ReportsRunning_ThenAppliesAndReportsTheCommandsAnswer()
    {
        var starts = new FakeRunStartClient();
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch(
                [new WorkerCommand(1, 1, 1, AgentCommandType.Steer, Attempt: 1, Mode: DeliveryMode.Enqueue, Message: "Use PostgreSQL.")],
                NextSequence: 1,
                HasMore: false)));
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(starts, commands, host);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // The report came after the adapter started (the host had a session to accept the command), the steer was
        // applied and reported Applied, and the adapter's queue holds exactly the one instruction. SPEC §11.2, §16.7.
        var reported = Assert.Single(starts.Reported);
        Assert.Equal(1, reported.RunId);
        Assert.Equal(3, reported.LeaseEpoch);

        var acknowledgement = Assert.Single(commands.Acknowledgements);
        Assert.Equal(1, acknowledgement.CommandId);
        Assert.Equal(CommandDeliveryStatus.Applied, acknowledgement.Report.Status);
        var queued = Assert.Single(runtime.QueuedInstructions());
        Assert.Equal(DeliveryMode.Enqueue, queued.Mode);
    }

    [Fact]
    public async Task AnAssignedRun_NeverClaims()
    {
        var leases = new FakeLeaseClient();
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch([new WorkerCommand(1, 1, 1, AgentCommandType.Steer, Attempt: 1)], NextSequence: 1, HasMore: false)));
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), commands, host, leases: leases);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // The Worker holds the lease and the Supervisor is assigned a run. A claim from this process is the second
        // holder ADR-0045 removes, so the claim path is gone rather than gated. SPEC §11.3, ADR-0045.
        Assert.Equal(0, leases.ClaimCount);
    }

    [Fact]
    public async Task AnEndedAdapter_ReportsTheRunFinished_AndStopsTheSession()
    {
        var finishes = new FakeRunFinishClient();
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), new FakeCommandClient(), host, finishes: finishes);

        await RunUntilAsync(loop, () =>
        {
            // End the fake adapter once it has started, as a real process would when its session ends.
            if (runtime.StartedTasks.Count > 0 && finishes.Reported.Count == 0)
            {
                runtime.EndSession("fake-session-1", exitCode: 0);
            }

            return finishes.Reported.Count >= 1;
        });

        // The adapter's session ending is the observation that ends the run; the Worker still holds the lease while
        // the report is made, and the Supervisor stops its own session. SPEC §11.2, §11.3, ADR-0045.
        var reported = Assert.Single(finishes.Reported);
        Assert.Equal(1, reported.Lease.RunId);
        Assert.Equal(AgentRunOutcome.Completed, reported.Outcome);
        Assert.False(runtime.HasSession("fake-session-1"));
    }

    [Fact]
    public async Task AnAdapterThatExitsNonZero_IsReportedFailed_NeverCompleted()
    {
        var finishes = new FakeRunFinishClient();
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), new FakeCommandClient(), host, finishes: finishes);

        await RunUntilAsync(loop, () =>
        {
            if (runtime.StartedTasks.Count > 0 && finishes.Reported.Count == 0)
            {
                runtime.EndSession("fake-session-1", exitCode: 2);
            }

            return finishes.Reported.Count >= 1;
        });

        Assert.Equal(AgentRunOutcome.Failed, Assert.Single(finishes.Reported).Outcome);
    }

    [Fact]
    public async Task AFailedAdapter_LogsTheExitDetailAtWarning()
    {
        var finishes = new FakeRunFinishClient();
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);
        var logs = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));

        var loop = CreateLoop(
            new FakeRunStartClient(),
            new FakeCommandClient(),
            host,
            finishes: finishes,
            logger: loggerFactory.CreateLogger<SupervisorLoop>());

        const string detail = "The Pi RPC output stream failed: broken pipe.";
        await RunUntilAsync(loop, () =>
        {
            if (runtime.StartedTasks.Count > 0 && finishes.Reported.Count == 0)
            {
                runtime.EndSession("fake-session-1", exitCode: 2, detail: detail);
            }

            return finishes.Reported.Count >= 1;
        });

        // A Failed report carries only the outcome, so the redacted reason must reach the log instead of being
        // captured and dropped. SPEC §11.2, §11.4.
        Assert.Equal(AgentRunOutcome.Failed, Assert.Single(finishes.Reported).Outcome);
        Assert.Contains(logs.Messages, message =>
            message.Contains("[Warning]", StringComparison.Ordinal)
            && message.Contains(detail, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnsupportedMode_EndsTheDeliveryFailed_AndTheAdapterQueueStaysEmpty()
    {
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch(
                [new WorkerCommand(1, 1, 1, AgentCommandType.Steer, Attempt: 1, Mode: DeliveryMode.Immediate, Message: "Now.")],
                NextSequence: 1,
                HasMore: false)));
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), commands, host);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // LC-02: an explicit capability error, the delivery Failed with that code, and no silent Immediate -> Enqueue
        // downgrade — proven by the adapter's queue being empty. SPEC §16.3.
        var acknowledgement = Assert.Single(commands.Acknowledgements);
        Assert.Equal(CommandDeliveryStatus.Failed, acknowledgement.Report.Status);
        Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, acknowledgement.Report.ErrorCode);
        Assert.Empty(runtime.QueuedInstructions());
    }

    [Fact]
    public async Task AStartReportTheWorkerFences_StopsTheSession()
    {
        var starts = new FakeRunStartClient { Outcome = RunStartOutcome.Fenced };
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(starts, new FakeCommandClient(), host);

        await RunUntilAsync(loop, () => !runtime.HasSession("fake-session-1"));

        // A run the Worker will not record as running must not keep working: the session is stopped rather than
        // held, which is the fail-closed direction. SPEC §11.3, ADR-0045.
        Assert.False(runtime.HasSession("fake-session-1"));
    }

    [Fact]
    public async Task AWorkerHeartbeatThatCannotBeConfirmed_StopsTheSupervisorBeforeItStartsTheAdapter()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient();
        workers.Heartbeats.Enqueue(null);
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), new FakeCommandClient(), host, leases: leases, workers: workers);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await loop.StartAsync(CancellationToken.None);
            await (loop.ExecuteTask ?? Task.CompletedTask);
        });

        // LC-09: an assigned Supervisor that cannot confirm the Worker must not look healthy and start a run.
        Assert.Equal(0, leases.ClaimCount);
        Assert.Empty(runtime.StartedTasks);
    }

    [Fact]
    public async Task ADrainingWorker_StopsTheSupervisorBeforeItStartsTheAdapter()
    {
        var workers = new FakeWorkerClient();
        workers.Heartbeats.Enqueue(WorkerState.Draining);
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(new FakeRunStartClient(), new FakeCommandClient(), host, workers: workers);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await loop.StartAsync(CancellationToken.None);
            await (loop.ExecuteTask ?? Task.CompletedTask);
        });

        Assert.Empty(runtime.StartedTasks);
    }

    [Fact]
    public async Task TheSupervisorHeartbeatsTheWorkerRegistration_OnTheConfiguredInterval()
    {
        var workers = new FakeWorkerClient();
        var loop = CreateLoop(
            new FakeRunStartClient(),
            new FakeCommandClient(),
            Host(),
            workers: workers,
            heartbeatInterval: TimeSpan.FromSeconds(1));

        await RunUntilAsync(loop, () => workers.Sequence.Count(s => s == "heartbeat") >= 2);

        // The registration is the Worker's, and the assigned Supervisor re-reads it as liveness: without a heartbeat
        // it would keep working through a Worker that had been drained. ADR-0025, ADR-0045.
        Assert.Contains("heartbeat", workers.Sequence);
        Assert.Empty(workers.Registered);
    }

    private static AgentSupervisor Host() =>
        new(new FakeAgentRuntime(), NullLogger<AgentSupervisor>.Instance);

    private static SupervisorLoop CreateLoop(
        FakeRunStartClient starts,
        FakeCommandClient commands,
        AgentSupervisor host,
        FakeLeaseClient? leases = null,
        FakeWorkerClient? workers = null,
        TimeSpan? heartbeatInterval = null,
        FakeRunFinishClient? finishes = null,
        ILogger<SupervisorLoop>? logger = null) =>
        new(
            leases ?? new FakeLeaseClient(),
            starts,
            finishes ?? new FakeRunFinishClient(),
            commands,
            workers ?? new FakeWorkerClient(),
            Lease(),
            host,
            Options(heartbeatInterval),
            new AutoAdvancingTimeProvider(Now),
            logger ?? NullLogger<SupervisorLoop>.Instance);

    private static async Task RunUntilAsync(SupervisorLoop loop, Func<bool> until)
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
            await loop.StopAsync(CancellationToken.None);
        }
    }
}
