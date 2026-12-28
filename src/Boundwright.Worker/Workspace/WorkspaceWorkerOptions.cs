namespace Boundwright.Worker.Workspace;

/// <summary>
/// Where the Worker's control surface is reachable from an attempt namespace. The peer is configuration, not a
/// request field: an attempt cannot widen its own policy to name another Worker or a cloud host. SPEC §6.2,
/// §17 SEC-03, ADR-0045.
/// </summary>
public sealed class WorkspaceWorkerOptions
{
    /// <summary>The namespace whose Worker Service the attempt's egress policy admits.</summary>
    public string Namespace { get; set; } = "platform";

    /// <summary>The Worker control surface's port, as the Service and the attempt policy both express it.</summary>
    public int Port { get; set; } = 8081;
}
