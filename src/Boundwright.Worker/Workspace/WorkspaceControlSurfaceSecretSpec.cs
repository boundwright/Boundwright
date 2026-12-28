namespace Boundwright.Worker.Workspace;

/// <summary>
/// The purpose-built Secret carrying only the Supervisor's per-run control-surface capability. It is separate from the
/// agent's credential Secret so a projected mount of the Supervisor's Secret cannot expose the capability to the agent
/// container. It exists for exactly the Job's epoch and is deleted with it (SPEC §17 SEC-06, ADR-0045).
/// </summary>
public sealed record WorkspaceControlSurfaceSecretSpec
{
    public required string Name { get; init; }

    /// <summary>The capability the Supervisor presents alongside the lease tuple. Never the Worker's Control Plane token.</summary>
    public string Capability { get; init; } = string.Empty;

    public override string ToString() =>
        $"WorkspaceControlSurfaceSecretSpec(name={Name}, " +
        $"capability={(string.IsNullOrEmpty(Capability) ? "none" : "present")})";
}
