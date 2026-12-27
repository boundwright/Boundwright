namespace Boundwright.Worker.Workspace;

/// <summary>
/// The enforcing egress proxy a workspace may reach. The namespace and port are configuration so the
/// rendered NetworkPolicy agrees with the chart that deploys the proxy, and the URL is the value the Job
/// exports as its proxy variables so git and gh take the only permitted path (SPEC §6.2, §17 SEC-03).
/// </summary>
public sealed class WorkspaceEgressProxyOptions
{
    public string Namespace { get; set; } = "platform";
    public int Port { get; set; } = 3128;

    /// <summary>The proxy's absolute URL, for example <c>http://boundwright-egress.platform.svc.cluster.local:3128</c>.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Hosts that must bypass the proxy because they are direct peers, notably the Gateway and loopback. It must not
    /// name a whole suffix such as <c>.svc</c>: that would bypass the proxy for every cluster Service, which the
    /// attempt allow-policy does not admit (SPEC §17 SEC-03).
    /// </summary>
    public string NoProxy { get; set; } = "localhost,127.0.0.1";
}
