using Microsoft.Extensions.Configuration;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// The Supervisor starts only with the run the Worker assigned it. An absent or partial assignment is a startup
/// refusal, because the alternative is a Supervisor that starts and claims — the second holder ADR-0045 removes.
/// SPEC §11.3, §19 LC-09.
/// </summary>
public sealed class SupervisorAssignmentOptionsTests
{
    private static IConfiguration Configured(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    private static (string Key, string Value)[] Complete() =>
    [
        ("Supervisor:Assignment:RunId", "41"),
        ("Supervisor:Assignment:LeaseId", "9"),
        ("Supervisor:Assignment:LeaseEpoch", "3"),
        ("Supervisor:Assignment:LeaseExpiresAt", "2026-12-01T12:01:00+00:00"),
        ("Supervisor:Assignment:TaskId", "7"),
        ("Supervisor:Assignment:RequirementsRevision", "2"),
        ("Supervisor:Assignment:AttemptId", "attempt-41"),
        ("Supervisor:Assignment:RepositoryUrl", "https://github.com/boundwright/example.git"),
        ("Supervisor:Assignment:Branch", "issue-123-assigned"),
        ("Supervisor:Assignment:Instruction", "Implement the slice."),
        ("Supervisor:Assignment:AttemptToken", "attempt-token"),
        ("Supervisor:Assignment:SteerKey", "steer-key"),
    ];

    [Fact]
    public void ACompleteAssignment_BecomesTheLeaseTheWorkerHolds()
    {
        var options = SupervisorAssignmentOptions.Bind(Configured(Complete()));

        var lease = options.ToLease();

        Assert.Equal(41, lease.RunId);
        Assert.Equal(9, lease.LeaseId);
        Assert.Equal(3, lease.LeaseEpoch);
        Assert.Equal(7, lease.TaskId);
        Assert.Equal(2, lease.RequirementsRevision);
        Assert.Equal("attempt-41", lease.AttemptId);
        Assert.Equal("issue-123-assigned", lease.Branch);
        Assert.Equal("attempt-token", lease.AttemptToken);
        Assert.Equal("steer-key", lease.SteerKey);
    }

    [Fact]
    public void NoAssignment_ThrowsBeforeTheHostCanStart()
    {
        // The Supervisor must not start and claim when nothing assigned it a run. SPEC §19 LC-09, ADR-0045.
        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorAssignmentOptions.Bind(Configured()));

        Assert.Contains("Supervisor:Assignment", exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SupervisorAssignmentOptions.RunId), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssignmentWithoutItsTuple_Throws()
    {
        var settings = Complete()
            .Where(s => s.Key is not "Supervisor:Assignment:LeaseId" and not "Supervisor:Assignment:LeaseEpoch")
            .ToArray();

        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorAssignmentOptions.Bind(Configured(settings)));

        Assert.Contains(nameof(SupervisorAssignmentOptions.LeaseId), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SupervisorAssignmentOptions.LeaseEpoch), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssignmentWithoutAnExpiry_Throws()
    {
        var settings = Complete()
            .Where(s => s.Key is not "Supervisor:Assignment:LeaseExpiresAt")
            .ToArray();

        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorAssignmentOptions.Bind(Configured(settings)));

        Assert.Contains(nameof(SupervisorAssignmentOptions.LeaseExpiresAt), exception.Message, StringComparison.Ordinal);
    }
}
