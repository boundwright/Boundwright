namespace Boundwright.Worker.Workspace;

/// <summary>
/// The agent Job one attempt runs, as plain values. Every field is operator configuration or the attempt's own
/// identifiers; nothing here comes from a request, so an attempt cannot change its image, its credential, or its
/// privileges (SPEC §16.8, §17 SEC-02, ADR-0028).
/// </summary>
/// <remarks>
/// The shape follows the documented example Pod: non-root uid 10001, no automounted ServiceAccount token, and the
/// image's own entrypoint. The Supervisor and Pi configuration inside the image is the image's business; the Job only
/// says which attempt it is and where its workspace is.
/// </remarks>
public sealed record WorkspaceAgentSpec
{
    /// <summary>The Job's name, derived from the attempt id and lease epoch so a requeue is a different Job.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The lease epoch this Job belongs to. It is the label the reconcile path compares with the live Job, so a Failed Job
    /// from an older epoch is replaced and a Failed Job from the current epoch is left for the Control Plane to fail.
    /// </summary>
    public required long LeaseEpoch { get; init; }

    /// <summary>The agent image, digest-pinned by the operator. A tag alone is refused by the chart's own check.</summary>
    public required string Image { get; init; }

    /// <summary>The purpose-built Secret carrying the attempt and installation tokens, referenced but never copied into the Job.</summary>
    public required string SecretName { get; init; }

    /// <summary>
    /// The Job's outer runtime fuse. It is the run's remaining deadline plus the configured finalization reserve, so
    /// the finalization window is not cut short while the application deadline still bounds ordinary work (SPEC §16.8).
    /// </summary>
    public required long ActiveDeadlineSeconds { get; init; }

    /// <summary>The task revision identifiers the image needs to name what it is working on.</summary>
    public required long TaskId { get; init; }

    public required long RequirementsRevision { get; init; }

    /// <summary>
    /// The repository the agent clones into its workspace, and the branch to check out. Part of the task's revision, so this
    /// is platform data the image reads directly; a Job that omitted them started Pi in an empty workspace, which is what
    /// the K3s run observed (#117).
    /// </summary>
    public required string RepositoryUrl { get; init; }

    public required string RepositoryBranch { get; init; }

    /// <summary>The task revision's instruction, delivered to the runtime as its prompt rather than an environment value.</summary>
    public required string Instruction { get; init; }

    /// <summary>The OpenAI-compatible Gateway address, configured rather than derived from a deployment name.</summary>
    public required string GatewayBaseUrl { get; init; }

    /// <summary>
    /// The coding runtime the image runs, selecting its environment contract from
    /// <see cref="AgentRuntimeEnvironmentCatalog"/>. Resolved to an <see cref="IAgentRuntimeEnvironment"/> by the renderer, so
    /// this record and the Job never name one runtime's variables. Operator configuration, never a request field.
    /// </summary>
    public required string Runtime { get; init; }

    /// <summary>
    /// The model id the runtime's provider configuration names. Required, because the documented image refuses to start
    /// without it: an attempt that reached the provider with an unset model would be the silent failure SEC-08 and SPEC
    /// §19 forbid. Operator configuration, never a request field.
    /// </summary>
    public required string Model { get; init; }

    /// <summary>The served model's context window, passed through only when the operator declared it.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>The model's maximum output tokens, passed through only when the operator declared it.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>The mandatory HTTP(S) proxy the agent's git and gh calls use to reach GitHub.</summary>
    public required string ProxyUrl { get; init; }

    public required string NoProxy { get; init; }

    /// <summary>The Pod's explicit termination grace, kept strictly below the Worker's stop timeout.</summary>
    public required long TerminationGracePeriodSeconds { get; init; }

    /// <summary>The entrypoint the image documents. Empty means the image's own <c>ENTRYPOINT</c>.</summary>
    public string Command { get; init; } = "/usr/local/bin/boundwright-entrypoint";

    /// <summary>
    /// The arguments passed to <see cref="Command"/>. Required when <see cref="Command"/> is set: Kubernetes <c>command</c>
    /// replaces the image's <c>ENTRYPOINT</c> **and discards its <c>CMD</c>**, so a Job that set only the entrypoint ran it
    /// with no arguments — the entrypoint logged `starting:` with nothing after it and exited 0, which the Job reported as
    /// success while the agent never ran (#117). The documented image's <c>CMD</c> is <c>["pi"]</c>.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = ["pi"];

    /// <summary>How many times the Job is retried before it is Failed. One retry absorbs a transient image pull.</summary>
    public int BackoffLimit { get; init; } = 1;

    /// <summary>
    /// The pull Secret the attempt Pod references, or empty when the node can pull the image anonymously. A credential, so
    /// it is named here and never inlined: the Secret lives in the attempt namespace beside the Job (SEC-08, §17).
    /// </summary>
    public string ImagePullSecret { get; init; } = string.Empty;

    /// <summary>The workspace mount every agent sees. The same path the Supervisor documents.</summary>
    public string WorkspacePath { get; init; } = "/workspace";

    /// <summary>The user and group the container runs as; the image's own uid, so a shared volume has one owner.</summary>
    public long RunAsUser { get; init; } = 10001;

    /// <summary>
    /// The container's limits. They come from the operator's quota, not from a constant in the renderer: a Job asking for
    /// more than the namespace's <see cref="WorkspaceQuotaSpec"/> allows is refused by admission with a 403 that looks
    /// like an authority denial, and the Worker would stop taking work over a value it set itself (SPEC §16.8).
    /// </summary>
    public required WorkspaceAgentResources Resources { get; init; }
}
