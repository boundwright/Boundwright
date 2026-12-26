namespace Boundwright.Worker;

/// <summary>
/// The purpose-built Secret the attempt Pod reads its credentials and the Supervisor's per-run capability from. It
/// exists for exactly the life of the Job's epoch and is deleted with the namespace; no token is written into the Job
/// spec or the image (SPEC §17 SEC-06, ADR-0028, ADR-0045).
/// </summary>
/// <remarks>
/// The values are the lease's plaintext credentials for the moment of apply. A generated record text would render
/// them, so <see cref="ToString"/> reports only presence — the same rule the lease and grant records follow.
/// </remarks>
public sealed record WorkspaceAgentSecretSpec
{
    public required string Name { get; init; }

    /// <summary>The attempt-scoped token the agent presents to the LLM Gateway. Never the upstream model key.</summary>
    public string AttemptToken { get; init; } = string.Empty;

    /// <summary>The GitHub App installation token scoped to the run's repository.</summary>
    public string InstallationToken { get; init; } = string.Empty;

    /// <summary>
    /// The per-run capability the Supervisor presents to the Worker control surface. It is not the Worker's Control
    /// Plane credential, and the agent container does not receive it: only the Supervisor needs to speak for the run.
    /// </summary>
    public string ControlSurfaceCapability { get; init; } = string.Empty;

    public override string ToString() =>
        $"WorkspaceAgentSecretSpec(name={Name}, " +
        $"attemptToken={(string.IsNullOrEmpty(AttemptToken) ? "none" : "present")}, " +
        $"installationToken={(string.IsNullOrEmpty(InstallationToken) ? "none" : "present")}, " +
        $"controlSurfaceCapability={(string.IsNullOrEmpty(ControlSurfaceCapability) ? "none" : "present")})";
}
