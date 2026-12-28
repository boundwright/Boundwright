using System.Collections.Frozen;
using Boundwright.Worker.Runtime;
using Boundwright.Worker.Workspace.Cluster;

namespace Boundwright.Worker.Workspace;

/// <summary>
/// Everything one attempt's workspace must contain, as plain records with no Kubernetes types. The Worker
/// renders this to API objects and a test asserts it directly, so the security properties are checked
/// against the model rather than inferred from a manifest (SPEC §16.8, §17 SEC-02, SEC-03, ADR-0028).
/// </summary>
/// <remarks>
/// An immutable value: the template builds one, the reconciler compares it with what exists. Nothing on the
/// path from a lease to this value takes a size, a label, or a policy from the request, so an attempt cannot
/// widen its own quota or downgrade Pod Security.
/// </remarks>
public sealed record WorkspaceDesiredState
{
    /// <summary>The namespace, derived deterministically from the attempt id.</summary>
    public required string Namespace { get; init; }

    /// <summary>The labels every object carries. Always includes Pod Security <c>restricted</c>.</summary>
    public required FrozenDictionary<string, string> Labels { get; init; }

    public required WorkspacePvcSpec WorkspacePvc { get; init; }
    public required WorkspaceQuotaSpec Quota { get; init; }
    public required WorkspaceLimitRangeSpec LimitRange { get; init; }
    public required WorkspaceServiceAccountSpec ServiceAccount { get; init; }

    /// <summary>Ingress and egress are both denied by default; the allow policy re-opens only configured peers.</summary>
    public required WorkspaceNetworkSpec Network { get; init; }

    /// <summary>
    /// The agent Job this attempt runs, or <see langword="null"/> when the operator has not enabled a runtime. Optional
    /// because the namespace exists before an agent does: the Worker provisions it, records it, and only then has a
    /// run to start (SPEC §16.7, ADR-0028).
    /// </summary>
    public WorkspaceAgentSpec? Agent { get; init; }

    /// <summary>
    /// The purpose-built Secret the Job references. It is separate from the Job so no token can become a literal in
    /// the rendered PodSpec, and it is deleted with the attempt's Job rather than outliving it (SPEC §17 SEC-06).
    /// </summary>
    public WorkspaceAgentSecretSpec? AgentSecret { get; init; }

    /// <summary>
    /// The Supervisor-only Secret carrying the per-run capability. It is separate from <see cref="AgentSecret"/> so a
    /// projected mount of the Supervisor's Secret cannot put the capability in the agent container (ADR-0045).
    /// </summary>
    public WorkspaceControlSurfaceSecretSpec? ControlSurfaceSecret { get; init; }

    /// <summary>
    /// Never renders a credential. A generated record text would include the nested Secret's values, and this value is
    /// logged on the failure paths. The Secret itself overrides <c>ToString</c> for the same reason.
    /// </summary>
    public override string ToString() =>
        $"WorkspaceDesiredState(namespace={Namespace}, agent={(Agent is null ? "none" : Agent.Name)})";

    /// <summary>
    /// The attempt Job's fields, in one place so the main check stays readable. Every one of them is copied straight from
    /// configuration by the template, so a bad value is caught here rather than by the API server at apply (SPEC §16.7).
    /// </summary>
    private static void ValidateAgent(WorkspaceAgentSpec? agent)
    {
        if (agent is null)
        {
            return;
        }

        // Each rule is one entry, so the set of checks is a list a reader can scan rather than a ladder of `if`s. The first
        // failure is the refusal, with the message that says which field is wrong (SPEC §16.7).
        (bool Holds, string Message)[] rules =
        [
            (WorkspaceAgentOptions.IsDigestPinned(agent.Image),
                $"The attempt Job's image '{agent.Image}' is not digest-pinned; SEC-08 requires name@sha256:<64 hex>."),
            (AgentRuntimeEnvironmentCatalog.Contains(agent.Runtime),
                $"The attempt Job's runtime '{agent.Runtime}' is not registered."),
            (!string.IsNullOrWhiteSpace(agent.Model),
                "The attempt Job needs a configured model id; the agent image refuses to start without one (SPEC §19 LC-09)."),
            (agent.ContextWindow is null or > 0 && agent.MaxOutputTokens is null or > 0,
                "The attempt Job's ContextWindow and MaxOutputTokens must be positive when they are set."),
            (string.IsNullOrWhiteSpace(agent.Command) || agent.Arguments.Count > 0,
                "The attempt Job's entrypoint needs at least one argument; command replaces the image's CMD, so a bare "
                + "entrypoint runs no subcommand and exits 0 (SPEC §16.7)."),
            (agent.RunAsUser > 0, "The attempt Job's RunAsUser must be positive."),
            (!string.IsNullOrWhiteSpace(agent.WorkspacePath) && agent.WorkspacePath.StartsWith('/'),
                "The attempt Job's WorkspacePath must be an absolute path."),
            (agent.BackoffLimit >= 0, "The attempt Job's BackoffLimit must not be negative."),
            (agent.ActiveDeadlineSeconds > 0,
                "The attempt Job needs a positive activeDeadlineSeconds derived from the run deadline."),
            (agent.TerminationGracePeriodSeconds > 0,
                "The attempt Job needs a positive termination grace, kept below the Worker's stop timeout."),
            (agent.TaskId > 0 && agent.RequirementsRevision > 0,
                "The attempt Job's task and requirements revision ids must be positive."),
            (!string.IsNullOrWhiteSpace(agent.SecretName) && !string.IsNullOrWhiteSpace(agent.GatewayBaseUrl),
                "The attempt Job needs a Secret name and a configured Gateway base URL."),
            (!string.IsNullOrWhiteSpace(agent.RepositoryUrl) && !string.IsNullOrWhiteSpace(agent.RepositoryBranch),
                "The attempt Job needs the task revision's repository URL and branch; the image clones from them "
                + "(SPEC §16.7)."),
            (!string.IsNullOrWhiteSpace(agent.ProxyUrl),
                "The attempt Job needs the configured egress proxy URL so git and gh use the only permitted path."),
        ];

        foreach (var (holds, message) in rules)
        {
            if (!holds)
            {
                throw new InvalidOperationException(message);
            }
        }
    }

    private static readonly string[] RequiredPodSecurityLabels =
    [
        "pod-security.kubernetes.io/enforce",
        "pod-security.kubernetes.io/enforce-version",
        "pod-security.kubernetes.io/audit",
        "pod-security.kubernetes.io/audit-version",
        "pod-security.kubernetes.io/warn",
        "pod-security.kubernetes.io/warn-version",
    ];

    /// <summary>
    /// Asserts the model's negative controls before anything is applied: Pod Security is restricted and complete, both
    /// policy types are present, an allow list exists, and the agent Job's fields are usable. The template is fixed, so
    /// failing here is a bug or a misconfiguration rather than something to work around, and rejecting it before apply
    /// keeps a value the API server would refuse from becoming a provision that retries forever (SPEC §17 SEC-02, SEC-03,
    /// §16.7, ADR-0028).
    /// </summary>
    public void Validate()
    {
        ValidateAgent(Agent);
        ValidateRenderedTogether();
        ValidateSecretSeparation();
        ValidateNamespaceAndLabels();
        ValidateNetwork();
    }

    /// <summary>
    /// The Job, its credential Secret, and the Supervisor capability Secret are rendered together or not at all. One
    /// without the others is a workspace whose attempt either has no credential or names a Secret nobody wrote, which the
    /// API server refuses at apply — mapped by the provisioner to a retry that never converges. SPEC §17 SEC-06, ADR-0045.
    /// </summary>
    private void ValidateRenderedTogether()
    {
        if ((Agent is null) != (AgentSecret is null)
            || (Agent is null) != (ControlSurfaceSecret is null))
        {
            throw new InvalidOperationException("A workspace must render the agent Job, its credential Secret, and the Supervisor capability Secret together, or neither. SPEC §17 SEC-06, ADR-0045.");
        }

        if (Agent is { } job && AgentSecret is { } secret && job.SecretName != secret.Name)
        {
            throw new InvalidOperationException("The attempt Job must reference the same purpose-built Secret the workspace renders (SPEC §17 SEC-06).");
        }
    }

    /// <summary>
    /// The capability must never share a Secret with the agent credential, or a mount of the one would hand the other to
    /// the container it was kept away from. ADR-0045.
    /// </summary>
    private void ValidateSecretSeparation()
    {
        if (ControlSurfaceSecret is { } capability
            && (string.IsNullOrWhiteSpace(capability.Name) || capability.Name == AgentSecret?.Name))
        {
            throw new InvalidOperationException("The Supervisor capability must live in its own named Secret, never the agent credential Secret (ADR-0045).");
        }
    }

    /// <summary>
    /// A namespace must be named, carry <em>every</em> Pod Security label, and carry none that names a level below the
    /// template's. A partial set and an edited level are both silent relaxations, and Pod Security is the control that
    /// makes the rest of the namespace's policy meaningful. SPEC §17 SEC-02.
    /// </summary>
    private void ValidateNamespaceAndLabels()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Namespace);

        foreach (var (key, value) in Labels)
        {
            if (key.StartsWith("pod-security.kubernetes.io/", StringComparison.Ordinal)
                && value is not WorkspaceLabels.PodSecurityLevel and not "latest")
            {
                throw new InvalidOperationException(
                    $"Pod Security label '{key}' is '{value}', not '{WorkspaceLabels.PodSecurityLevel}'. A template may not downgrade Pod Security. SPEC §17 SEC-02.");
            }
        }

        if (RequiredPodSecurityLabels.Any(required => !Labels.ContainsKey(required)))
        {
            throw new InvalidOperationException(
                "A workspace namespace must carry every Pod Security label; a partial set is a silent downgrade. SPEC §17 SEC-02.");
        }
    }

    /// <summary>
    /// Default-deny both ways, no automounted API token, and every peer renderable: a peer namespace is a
    /// <c>matchLabels</c> value the API server validates and a CIDR becomes an <c>ipBlock</c>, so a value that is neither
    /// would widen the selector or be refused at apply, and a peer with no usable port would admit nothing.
    /// SPEC §17 SEC-02, SEC-03.
    /// </summary>
    private void ValidateNetwork()
    {
        if (!Network.PolicyTypes.Contains(NetworkPolicyType.Ingress, StringComparer.Ordinal)
            || !Network.PolicyTypes.Contains(NetworkPolicyType.Egress, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "A workspace namespace must be default-deny for both ingress and egress. SPEC §17 SEC-03.");
        }

        if (ServiceAccount.AutomountServiceAccountToken)
        {
            throw new InvalidOperationException(
                "A workspace ServiceAccount must not automount an API token. SPEC §17 SEC-02.");
        }

        if (Network.AllowedPeers.Count == 0)
        {
            throw new InvalidOperationException(
                "A workspace allow policy must name at least the proxy, Gateway, and DNS peers; an empty allow list would starve the workload. SPEC §17 SEC-03.");
        }

        static bool HasUsableDestination(WorkspacePeerSpec peer) =>
            (peer.Namespace is { } ns
                ? WorkspacePeerNamespace.IsValid(ns)
                : peer.Cidrs.Count > 0)
            && peer.Cidrs.All(WorkspaceCidr.IsValid);

        if (Network.AllowedPeers.Any(peer =>
                !HasUsableDestination(peer)
                || peer.Ports.Count == 0
                || peer.Ports.Any(port => string.IsNullOrWhiteSpace(port.Protocol) || port.Port is <= 0 or > 65535)))
        {
            throw new InvalidOperationException(
                "Every workspace peer needs a DNS-1123 namespace or an explicit CIDR, and at least one valid protocol/port; an invalid selector or port would widen the policy, be rejected by the API server, or admit nothing. SPEC §17 SEC-03.");
        }
    }
}
