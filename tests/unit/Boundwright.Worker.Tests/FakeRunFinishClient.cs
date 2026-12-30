using Boundwright.Contracts.Lifecycle;

namespace Boundwright.Worker.Tests;

public sealed class FakeRunFinishClient : IRunFinishClient
{
    public List<(WorkerLease Lease, AgentRunOutcome Outcome)> Reports { get; } = [];

    public RunFinishOutcome Result { get; set; } = RunFinishOutcome.Accepted;

    public Task<RunFinishOutcome> ReportFinishedAsync(
        WorkerLease lease,
        AgentRunOutcome outcome,
        CancellationToken cancellationToken)
    {
        Reports.Add((lease, outcome));
        return Task.FromResult(Result);
    }
}
