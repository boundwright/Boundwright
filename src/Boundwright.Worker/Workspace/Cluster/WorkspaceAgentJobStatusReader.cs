using k8s.Models;

namespace Boundwright.Worker.Workspace.Cluster;

/// <summary>
/// Reads a Kubernetes Job's status into the terminal observation the Worker reports to the Control Plane. Kept apart
/// from <see cref="KubernetesWorkspaceCluster"/> so the mapping can be asserted with a real <see cref="V1JobStatus"/>
/// and no API server, exactly as <see cref="KubernetesRefusal"/> isolates the refusal rule. SPEC §16.7, §11.3.
/// </summary>
/// <remarks>
/// A Job is terminal only when one of its <c>Complete</c>/<c>Failed</c> conditions is <c>True</c>. The
/// <c>status.failed</c> counter is deliberately not consulted on its own: it counts Pods that have failed so far, and
/// the controller keeps replacing them until that count rises above <c>backoffLimit</c>, so a still-retrying Job with
/// one failed Pod is running, not failed. Reading the counter as terminal would discard the retry the operator
/// configured.
/// </remarks>
public static class WorkspaceAgentJobStatusReader
{
    /// <summary>
    /// The Job's terminal state, or <see cref="WorkspaceAgentJobState.Running"/> while it is still in progress.
    /// <c>status.succeeded</c> is safe to treat as terminal because the Job runs one completion, but a failed attempt is
    /// confirmed only by the <c>Failed</c> condition being true.
    /// </summary>
    public static WorkspaceAgentJobStatus Read(V1JobStatus? status)
    {
        if (status is null)
        {
            return WorkspaceAgentJobStatus.Running();
        }

        // Check the failure condition before success: an active-deadline or backoff exhaustion marks the Job Failed even
        // when an earlier Pod happened to succeed, and the attempt's outcome must be the failure.
        if (HasTrueCondition(status, "Failed"))
        {
            return WorkspaceAgentJobStatus.Failed(Detail(status, "Job reported a failed condition."));
        }

        if (HasTrueCondition(status, "Complete") || status.Succeeded > 0)
        {
            return WorkspaceAgentJobStatus.Succeeded(Detail(status, "Job completed."));
        }

        return WorkspaceAgentJobStatus.Running();
    }

    private static bool HasTrueCondition(V1JobStatus status, string type) =>
        status.Conditions?.Any(condition =>
            string.Equals(condition.Type, type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(condition.Status, "True", StringComparison.OrdinalIgnoreCase)) == true;

    private static string Detail(V1JobStatus status, string fallback)
    {
        var condition = status.Conditions?.LastOrDefault(candidate =>
            IsTrue(candidate, "Failed") || IsTrue(candidate, "Complete"));

        return string.Join(
            " ",
            new[] { condition?.Reason, condition?.Message, fallback }
                .Where(value => !string.IsNullOrWhiteSpace(value)));

        static bool IsTrue(V1JobCondition condition, string type) =>
            string.Equals(condition.Type, type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(condition.Status, "True", StringComparison.OrdinalIgnoreCase);
    }
}
