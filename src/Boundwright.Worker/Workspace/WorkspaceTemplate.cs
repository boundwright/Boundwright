using Boundwright.ControlPlaneClients;
using Boundwright.Worker.Workspace.Cluster;

namespace Boundwright.Worker.Workspace;

/// <summary>
/// Renders <see cref="WorkspaceDesiredState"/> from a fixed template. There is no arbitrary PodSpec, Secret,
/// or manifest on this path: every field comes from <see cref="WorkspaceOptions"/> or the attempt's own
/// identifiers, and the shape is closed (SPEC §16.8, §17 SEC-02, SEC-03, ADR-0028).
/// </summary>
/// <remarks>
/// The template is a pure function of the attempt, its deadline, and the operator's configuration, so the same
/// attempt at the same instant always renders the same desired state. That is what makes a retry converge on
/// what a previous pass created rather than computing a second, different object (ADR-0028).
/// </remarks>
public sealed class WorkspaceTemplate(WorkspaceOptions options, WorkspaceAgentOptions agent)
{
    /// <summary>
    /// The namespace-only desired state for the existing workspace tests. Internal and agent-disabled on purpose: a
    /// production caller must supply a real lease, because this overload has no credentials or run deadline and must
    /// never render a Job. <see cref="Render(WorkerLease, DateTimeOffset)"/> is the only production entry point.
    /// </summary>
    internal WorkspaceDesiredState Render(long runId, string attemptId, long leaseEpoch = 1)
    {
        if (agent.Enabled)
        {
            throw new InvalidOperationException(
                "An enabled agent Job needs a real lease with its run deadline and credentials; the test-only overload must not render one.");
        }

        var deadline = DateTimeOffset.UnixEpoch.AddDays(1);
        return Render(
            new WorkerLease(
                LeaseId: 0,
                RunId: runId,
                LeaseEpoch: leaseEpoch,
                ExpiresAt: deadline,
                AttemptId: attemptId,
                TaskId: 1,
                RequirementsRevision: 1,
                Deadline: deadline),
            DateTimeOffset.UnixEpoch);
    }

    /// <summary>
    /// The desired state for <paramref name="lease"/>, validated before it is returned so a model that fails a
    /// negative control is never rendered or applied. <paramref name="now"/> is passed rather than read so the
    /// active deadline is a deterministic function of the run deadline.
    /// </summary>
    public WorkspaceDesiredState Render(WorkerLease lease, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lease.RunId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lease.LeaseEpoch);
        ArgumentException.ThrowIfNullOrWhiteSpace(lease.AttemptId);

        var runId = lease.RunId;
        var attemptId = lease.AttemptId;
        var leaseEpoch = lease.LeaseEpoch;
        var labels = WorkspaceLabels.For(runId, attemptId);

        var state = new WorkspaceDesiredState
        {
            Namespace = AttemptWorkspaceNames.Namespace(attemptId),
            Labels = labels.ToDictionary(),
            WorkspacePvc = new WorkspacePvcSpec
            {
                Name = AttemptWorkspaceNames.WorkspacePvc(attemptId),
                Size = Required(options.PvcSize, nameof(options.PvcSize)),
                StorageClass = Required(options.StorageClass, nameof(options.StorageClass)),
                ReclaimPolicy = Required(options.ReclaimPolicy, nameof(options.ReclaimPolicy)),
            },
            Quota = new WorkspaceQuotaSpec
            {
                Name = AttemptWorkspaceNames.ResourceQuota(attemptId),
                RequestsCpu = options.Quota.RequestsCpu,
                RequestsMemory = options.Quota.RequestsMemory,
                LimitsCpu = options.Quota.LimitsCpu,
                LimitsMemory = options.Quota.LimitsMemory,
                Pods = options.Quota.Pods,
                PersistentVolumeClaims = options.Quota.PersistentVolumeClaims,
                RequestsStorage = options.Quota.RequestsStorage,
            },
            LimitRange = new WorkspaceLimitRangeSpec
            {
                Name = AttemptWorkspaceNames.LimitRange(attemptId),
                DefaultRequestCpu = options.LimitRange.DefaultRequestCpu,
                DefaultRequestMemory = options.LimitRange.DefaultRequestMemory,
                DefaultCpu = options.LimitRange.DefaultCpu,
                DefaultMemory = options.LimitRange.DefaultMemory,
            },
            ServiceAccount = new WorkspaceServiceAccountSpec { AutomountServiceAccountToken = false },
            Network = new WorkspaceNetworkSpec
            {
                PolicyTypes = [NetworkPolicyType.Ingress, NetworkPolicyType.Egress],
                DefaultDenyPolicyName = AttemptWorkspaceNames.DefaultDenyPolicy(attemptId),
                AllowPolicyName = AttemptWorkspaceNames.AllowPolicy(attemptId),
                AllowedPeers =
                [
                    // The proxy is reached over TCP only: it is an HTTP CONNECT proxy, not a DNS server.
                    new WorkspacePeerSpec
                    {
                        Namespace = options.EgressProxy.Namespace,
                        Ports = [new WorkspacePeerPort("TCP", options.EgressProxy.Port)],
                    },
                    // The LLM Gateway is a direct peer, not a destination through the proxy: the attempt token
                    // is the credential and the Gateway enforces budget and model policy itself (SPEC §6.2,
                    // §15). A namespace-selected peer is preferred; an explicit CIDR is the operator's opt-in
                    // for a host-run Gateway. One of the two is required because an omitted peer would let the
                    // workspace render and then fail its first model request (SPEC §17 SEC-03, ADR-0040).
                    options.Gateway.Cidrs.Count == 0
                        ? new WorkspacePeerSpec
                        {
                            Namespace = Required(options.Gateway.Namespace, $"{nameof(options.Gateway)}:{nameof(options.Gateway.Namespace)}"),
                            Ports = [new WorkspacePeerPort("TCP", options.Gateway.Port)],
                        }
                        : new WorkspacePeerSpec
                        {
                            Cidrs = options.Gateway.Cidrs,
                            Ports = [new WorkspacePeerPort("TCP", options.Gateway.Port)],
                        },
                    // The Worker's control surface. The assigned Supervisor reaches the Control Plane through it, so
                    // this is the one arrow out of the attempt namespace besides the Gateway and the proxy, and it
                    // points at the trusted in-cluster Worker rather than the cloud host (SPEC §6.2, ADR-0045).
                    new WorkspacePeerSpec
                    {
                        Namespace = Required(options.Worker.Namespace, $"{nameof(options.Worker)}:{nameof(options.Worker.Namespace)}"),
                        Ports = [new WorkspacePeerPort("TCP", options.Worker.Port)],
                    },
                    // DNS answers on UDP 53 and, for truncated responses, TCP 53. Resolvers query UDP first, so
                    // a policy that allowed only TCP would drop name resolution inside the workspace.
                    new WorkspacePeerSpec
                    {
                        Namespace = options.Dns.Namespace,
                        Ports = [new WorkspacePeerPort("UDP", options.Dns.Port), new WorkspacePeerPort("TCP", options.Dns.Port)],
                    },
                ],
            },
        };

        if (agent.Enabled)
        {
            // The run deadline is the application boundary; the Job's fuse extends past it by the operator's
            // finalization reserve so the bounded finalization window is not cut short (SPEC §16.8).
            if (lease.Deadline is not { } deadline || deadline <= now)
            {
                throw new InvalidOperationException(
                    "The lease carries no future run deadline; refusing to start a Job without an outer fuse (SPEC §16.8).");
            }

            var remainingSeconds = Math.Ceiling((deadline - now).TotalSeconds);
            var activeDeadlineSeconds = (long)remainingSeconds + agent.FinalizationReserveSeconds;

            var secretName = AttemptWorkspaceNames.AgentSecret(attemptId, leaseEpoch);
            var gatewayBaseUrl = Required(options.Gateway.BaseUrl, $"{nameof(options.Gateway)}:{nameof(options.Gateway.BaseUrl)}");
            var proxyUrl = Required(options.EgressProxy.Url, $"{nameof(options.EgressProxy)}:{nameof(options.EgressProxy.Url)}");

            state = state with
            {
                AgentSecret = new WorkspaceAgentSecretSpec
                {
                    Name = secretName,
                    AttemptToken = lease.AttemptToken ?? string.Empty,
                    InstallationToken = lease.InstallationToken ?? string.Empty,
                },
                ControlSurfaceSecret = new WorkspaceControlSurfaceSecretSpec
                {
                    Name = AttemptWorkspaceNames.ControlSurfaceSecret(attemptId, leaseEpoch),
                    Capability = lease.ControlSurfaceToken ?? string.Empty,
                },
                Agent = new WorkspaceAgentSpec
                {
                    // The epoch is part of the name, so a run requeued at a higher epoch starts a new Job rather than
                    // reading the dead one. A same-epoch pass renders the same name, so convergence is a read.
                    Name = AttemptWorkspaceNames.AgentJob(attemptId, leaseEpoch),
                    LeaseEpoch = leaseEpoch,
                    Image = Required(agent.Image, "Agent:Image"),
                    SecretName = secretName,
                    ActiveDeadlineSeconds = activeDeadlineSeconds,
                    TaskId = lease.TaskId,
                    RequirementsRevision = lease.RequirementsRevision,
                    RepositoryUrl = lease.RepositoryUrl,
                    RepositoryBranch = lease.Branch,
                    Instruction = lease.Instruction,
                    GatewayBaseUrl = gatewayBaseUrl,
                    Runtime = Required(agent.Runtime, "Agent:Runtime"),
                    Model = Required(agent.Model, "Agent:Model"),
                    ContextWindow = agent.ContextWindow,
                    MaxOutputTokens = agent.MaxOutputTokens,
                    ProxyUrl = proxyUrl,
                    NoProxy = options.EgressProxy.NoProxy,
                    TerminationGracePeriodSeconds = agent.TerminationGracePeriodSeconds,
                    Command = agent.Command,
                    Arguments = agent.Arguments,
                    BackoffLimit = agent.BackoffLimit,
                    WorkspacePath = agent.WorkspacePath,
                    ImagePullSecret = agent.ImagePullSecret ?? string.Empty,
                    RunAsUser = agent.RunAsUser,
                    // The LimitRange's per-container defaults, not the quota's namespace totals: one agent consuming the
                    // whole namespace budget would leave nothing for a sidecar, and a hard-coded constant could exceed a
                    // lowered quota and be refused by admission (SPEC §16.8).
                    Resources = new WorkspaceAgentResources
                    {
                        RequestsCpu = options.LimitRange.DefaultRequestCpu,
                        RequestsMemory = options.LimitRange.DefaultRequestMemory,
                        LimitsCpu = options.LimitRange.DefaultCpu,
                        LimitsMemory = options.LimitRange.DefaultMemory,
                    },
                },
            };
        }

        state.Validate();
        return state;
    }

    /// <summary>
    /// A value the template cannot render without. Refusing here is a startup-time-shaped failure promoted to
    /// render time: the Worker's host validates these too, so a blank one is a bug rather than a request.
    /// </summary>
    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException(
                $"Worker:Workspace:{name} is required to render a workspace template; refusing to provision without it.")
            : value;
}
