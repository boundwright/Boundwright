namespace Boundwright.Worker.Workspace;

/// <summary>
/// The LLM Gateway a workspace may reach directly, so Copilot CLI can make a model call at all
/// (SPEC §6.2, §15, §17 SEC-03). The namespace and port are operator configuration, never a hostname
/// baked into the template: the rendered NetworkPolicy selects the namespace the Gateway actually runs
/// in, and a deployment that moves it changes configuration rather than code.
/// </summary>
public sealed class WorkspaceGatewayOptions
{
    /// <summary>
    /// The namespace the Gateway runs in. Required when workspace provisioning is enabled and <see cref="Cidrs"/> is
    /// empty. An unset value must stop the Worker rather than silently omit the peer: a workspace that cannot reach the
    /// Gateway fails at its first model request, and an allow rule for a default namespace nobody chose would widen the
    /// policy beyond what the operator configured. SPEC §6.2, §17 SEC-03.
    /// </summary>
    public string Namespace { get; set; } = string.Empty;

    /// <summary>The Gateway's TCP port, the one its Service exposes to attempt namespaces.</summary>
    public int Port { get; set; } = 8080;

    /// <summary>
    /// An off-cluster Gateway's explicit addresses, for example a host-run dev Gateway. When set, the attempt policy
    /// uses these CIDRs instead of <see cref="Namespace"/>; each must be a valid IPv4 or IPv6 CIDR (ADR-0040).
    /// </summary>
    public List<string> Cidrs { get; set; } = [];

    /// <summary>
    /// The OpenAI-compatible base URL the agent presents to Pi, for example
    /// <c>http://host.docker.internal:5249/v1</c>. It is configuration because the Gateway may be in the cluster or
    /// on the trusted host, and a baked-in service name would be wrong for one of them (SPEC §6.2, §15).
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;
}
