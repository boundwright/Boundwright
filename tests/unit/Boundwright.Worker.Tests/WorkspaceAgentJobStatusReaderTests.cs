using Boundwright.Worker.Workspace.Cluster;
using k8s.Models;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The mapping from a Kubernetes Job's status to the observation the Worker reports. The statuses reproduce what the API
/// server actually returns, so the rule is asserted without a cluster: a still-retrying Job with one failed Pod is
/// running, and a Job is terminal only when its <c>Complete</c>/<c>Failed</c> condition is <c>True</c> (SPEC §16.7, §11.3).
/// </summary>
public sealed class WorkspaceAgentJobStatusReaderTests
{
    [Fact]
    public void AFailedPodOnAStillRetryingJob_IsRunning_NotFailed()
    {
        // backoffLimit 1: after the first Pod fails, status.failed is 1 while the controller is about to start the second
        // attempt. Reading the counter as terminal would report Failed and kill the retry the operator configured.
        var status = new V1JobStatus
        {
            Failed = 1,
            Conditions =
            [
                new V1JobCondition
                {
                    Type = "Failed",
                    Status = "False",
                    Reason = "BackoffLimitExceeded",
                },
            ],
        };

        Assert.Equal(WorkspaceAgentJobState.Running, WorkspaceAgentJobStatusReader.Read(status).State);
    }

    [Fact]
    public void AnExhaustedBackoff_IsFailed()
    {
        var status = new V1JobStatus
        {
            Failed = 2,
            Conditions =
            [
                new V1JobCondition { Type = "Failed", Status = "True", Reason = "BackoffLimitExceeded", Message = "Job has reached the specified backoff limit" },
            ],
        };

        var observed = WorkspaceAgentJobStatusReader.Read(status);

        Assert.Equal(WorkspaceAgentJobState.Failed, observed.State);
        Assert.Contains("BackoffLimitExceeded", observed.Detail);
        Assert.Contains("backoff limit", observed.Detail);
    }

    [Fact]
    public void ACompleteCondition_IsSucceeded()
    {
        var status = new V1JobStatus
        {
            Succeeded = 1,
            Conditions =
            [
                new V1JobCondition { Type = "Complete", Status = "True", Reason = "CompletionsReached", Message = "Reached expected number of succeeded pods" },
            ],
        };

        var observed = WorkspaceAgentJobStatusReader.Read(status);

        Assert.Equal(WorkspaceAgentJobState.Succeeded, observed.State);
        Assert.Contains("CompletionsReached", observed.Detail);
    }

    [Fact]
    public void AFailedCondition_IsFailed_EvenWhenAnEarlierPodSucceeded()
    {
        // An active-deadline or backoff exhaustion marks the Job Failed even after a Pod reached success; the attempt's
        // outcome must be the failure, so the failure condition is checked first.
        var status = new V1JobStatus
        {
            Succeeded = 1,
            Failed = 1,
            Conditions =
            [
                new V1JobCondition { Type = "Complete", Status = "False" },
                new V1JobCondition { Type = "Failed", Status = "True", Reason = "DeadlineExceeded", Message = "Job was active longer than specified deadline" },
            ],
        };

        Assert.Equal(WorkspaceAgentJobState.Failed, WorkspaceAgentJobStatusReader.Read(status).State);
    }

    [Fact]
    public void AFailedConditionThatIsNotTrue_IsNotTerminal()
    {
        // A condition's Type alone says nothing; only Status == "True" is meaningful. A Failed condition already present
        // with Status "False" must not be read as a failure.
        var status = new V1JobStatus
        {
            Conditions = [new V1JobCondition { Type = "Failed", Status = "Unknown" }],
        };

        Assert.Equal(WorkspaceAgentJobState.Running, WorkspaceAgentJobStatusReader.Read(status).State);
    }

    [Fact]
    public void AJobWithNoStatus_IsRunning()
    {
        Assert.Equal(WorkspaceAgentJobState.Running, WorkspaceAgentJobStatusReader.Read(null).State);
        Assert.Equal(WorkspaceAgentJobState.Running, WorkspaceAgentJobStatusReader.Read(new V1JobStatus()).State);
    }
}
