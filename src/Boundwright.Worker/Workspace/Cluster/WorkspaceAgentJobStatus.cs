namespace Boundwright.Worker.Workspace.Cluster;

/// <summary>
/// The terminal state observed for the fixed agent Job belonging to one held attempt.
/// </summary>
public sealed record WorkspaceAgentJobStatus(WorkspaceAgentJobState State, string? Detail = null)
{
    public static WorkspaceAgentJobStatus Pending(string? detail = null) =>
        new(WorkspaceAgentJobState.Pending, detail);

    public static WorkspaceAgentJobStatus Running(string? detail = null) =>
        new(WorkspaceAgentJobState.Running, detail);

    public static WorkspaceAgentJobStatus Succeeded(string? detail = null) =>
        new(WorkspaceAgentJobState.Succeeded, detail);

    public static WorkspaceAgentJobStatus Failed(string? detail = null) =>
        new(WorkspaceAgentJobState.Failed, detail);
}

public enum WorkspaceAgentJobState
{
    Pending,
    Running,
    Succeeded,
    Failed,
}
