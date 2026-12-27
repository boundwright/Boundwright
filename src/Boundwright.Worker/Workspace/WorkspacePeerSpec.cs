namespace Boundwright.Worker.Workspace;

/// <summary>
/// One allowed egress peer, selected either by the namespace label every namespace carries or by an operator-supplied
/// CIDR for a Gateway that deliberately lives outside the cluster, plus the ports it accepts. A workspace still reaches
/// the internet only through the proxy; the only address-shaped peer is a Gateway the operator named explicitly
/// (ADR-0040, SPEC §17 SEC-03).
/// </summary>
public sealed record WorkspacePeerSpec
{
    public string? Namespace { get; init; }

    /// <summary>The explicit CIDRs for an off-cluster Gateway; empty for a namespace-selected peer.</summary>
    public IReadOnlyList<string> Cidrs { get; init; } = [];

    /// <summary>
    /// The ports the peer is reachable on, each with its protocol. A peer can answer on more than one protocol
    /// at the same port — DNS answers UDP 53 and TCP 53, and resolvers query UDP first — so a single port with a
    /// single protocol would drop the common case while looking reachable (SPEC §17 SEC-03).
    /// </summary>
    public required IReadOnlyList<WorkspacePeerPort> Ports { get; init; }
}

/// <summary>One transport and port a peer is reachable on, as a NetworkPolicy port entry.</summary>
public sealed record WorkspacePeerPort(string Protocol, int Port);
