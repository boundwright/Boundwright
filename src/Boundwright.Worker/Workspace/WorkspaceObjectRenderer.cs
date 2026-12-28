using Boundwright.Worker.Runtime;
using Boundwright.Worker.Workspace.Cluster;
using k8s.Models;

namespace Boundwright.Worker.Workspace;

/// <summary>
/// Renders a validated <see cref="WorkspaceDesiredState"/> to Kubernetes objects. Kept separate from the
/// client that applies them, so a test can assert the rendered security properties — restricted labels, no
/// automounted token, default-deny, quota, and the configured allowed peers — without a cluster (SPEC §17,
/// ADR-0028).
/// </summary>
/// <remarks>
/// Every object carries the same label set, which is what lets a cluster-wide query and a namespace-scoped
/// one agree on what belongs to an attempt. The objects are built from the model and nothing else; there is
/// no code here that copies a request field into a manifest.
/// </remarks>
public static class WorkspaceObjectRenderer
{
    private const string ApiVersion = "v1";
    private const string NetworkingApiVersion = "networking.k8s.io/v1";

    /// <summary>The component label every attempt's runtime object carries, so a query can find the agent without a name match.</summary>
    private const string AgentComponent = "agent";

    /// <summary>The container's name, and the resource key used for both its request and its limit.</summary>
    private const string AgentContainerName = "agent";
    private const string MemoryResource = "memory";

    /// <summary>The namespace, with its Pod Security labels and owner metadata.</summary>
    public static V1Namespace Namespace(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "Namespace",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Namespace,
            Labels = new Dictionary<string, string>(desired.Labels),
        },
    };

    /// <summary>
    /// The <c>default</c> ServiceAccount with automount off. Creating it explicitly overrides the one the
    /// namespace controller would otherwise create with automount on. SPEC §17 SEC-02.
    /// </summary>
    public static V1ServiceAccount ServiceAccount(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "ServiceAccount",
        Metadata = new V1ObjectMeta
        {
            Name = desired.ServiceAccount.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "service-account"),
        },
        AutomountServiceAccountToken = desired.ServiceAccount.AutomountServiceAccountToken,
    };

    /// <summary>The workspace PVC. Not owned by a Job, so its lifecycle is independent of one. SPEC §16.8.</summary>
    public static V1PersistentVolumeClaim WorkspacePvc(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "PersistentVolumeClaim",
        Metadata = new V1ObjectMeta
        {
            Name = desired.WorkspacePvc.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "workspace"),
        },
        Spec = new V1PersistentVolumeClaimSpec
        {
            AccessModes = [desired.WorkspacePvc.AccessMode],
            StorageClassName = desired.WorkspacePvc.StorageClass,
            Resources = new V1VolumeResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity>
                {
                    ["storage"] = new(desired.WorkspacePvc.Size),
                },
            },
        },
    };

    /// <summary>The per-attempt <c>ResourceQuota</c>.</summary>
    public static V1ResourceQuota ResourceQuota(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "ResourceQuota",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Quota.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "quota"),
        },
        Spec = new V1ResourceQuotaSpec
        {
            Hard = new Dictionary<string, ResourceQuantity>
            {
                ["requests.cpu"] = new(desired.Quota.RequestsCpu),
                ["requests.memory"] = new(desired.Quota.RequestsMemory),
                ["limits.cpu"] = new(desired.Quota.LimitsCpu),
                ["limits.memory"] = new(desired.Quota.LimitsMemory),
                ["pods"] = new(desired.Quota.Pods),
                ["persistentvolumeclaims"] = new(desired.Quota.PersistentVolumeClaims),
                ["requests.storage"] = new(desired.Quota.RequestsStorage),
            },
        },
    };

    /// <summary>The per-container <c>LimitRange</c>.</summary>
    public static V1LimitRange LimitRange(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "LimitRange",
        Metadata = new V1ObjectMeta
        {
            Name = desired.LimitRange.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "limits"),
        },
        Spec = new V1LimitRangeSpec
        {
            Limits =
            [
                new V1LimitRangeItem
                {
                    Type = "Container",
                    DefaultProperty = new Dictionary<string, ResourceQuantity>
                    {
                        ["cpu"] = new(desired.LimitRange.DefaultCpu),
                        [MemoryResource] = new(desired.LimitRange.DefaultMemory),
                    },
                    DefaultRequest = new Dictionary<string, ResourceQuantity>
                    {
                        ["cpu"] = new(desired.LimitRange.DefaultRequestCpu),
                        [MemoryResource] = new(desired.LimitRange.DefaultRequestMemory),
                    },
                },
            ],
        },
    };

    /// <summary>
    /// The default-deny policy. Both policy types, no rules: without them a pod in the namespace may reach
    /// every peer, which is the opposite of SPEC §17 SEC-03.
    /// </summary>
    public static V1NetworkPolicy DefaultDenyPolicy(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = NetworkingApiVersion,
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Network.DefaultDenyPolicyName,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "network"),
        },
        Spec = new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector(),
            PolicyTypes = [.. desired.Network.PolicyTypes],
            Ingress = [],
            Egress = [],
        },
    };

    /// <summary>
    /// The allow policy: egress to the configured proxy, LLM Gateway, and DNS only, each selected by the
    /// namespace label every namespace carries. There is no CIDR rule, so a workspace cannot reach the
    /// internet directly; the proxy is the only way out (SPEC §17 SEC-03).
    /// </summary>
    public static V1NetworkPolicy AllowPolicy(WorkspaceDesiredState desired)
    {
        var rules = desired.Network.AllowedPeers
            .Select(peer =>
            {
                var destinations = new List<V1NetworkPolicyPeer>();
                if (peer.Namespace is { } ns)
                {
                    destinations.Add(new V1NetworkPolicyPeer
                    {
                        NamespaceSelector = new V1LabelSelector
                        {
                            MatchLabels = new Dictionary<string, string>
                            {
                                ["kubernetes.io/metadata.name"] = ns,
                            },
                        },
                    });
                }

                destinations.AddRange(peer.Cidrs.Select(cidr => new V1NetworkPolicyPeer
                {
                    IpBlock = new V1IPBlock { Cidr = cidr },
                }));

                return new V1NetworkPolicyEgressRule
                {
                    To = destinations,
                    Ports = [.. peer.Ports.Select(port => new V1NetworkPolicyPort { Protocol = port.Protocol, Port = port.Port })],
                };
            })
            .ToList();

        return new V1NetworkPolicy
        {
            ApiVersion = NetworkingApiVersion,
            Kind = "NetworkPolicy",
            Metadata = new V1ObjectMeta
            {
                Name = desired.Network.AllowPolicyName,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWithComponent(desired, "network"),
            },
            Spec = new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector(),
                PolicyTypes = [NetworkPolicyType.Egress],
                Egress = rules,
            },
        };
    }

    /// <summary>
    /// The purpose-built Secret carrying the attempt and installation tokens. The Job references these keys through
    /// <c>valueFrom</c>, so no token appears in the PodSpec, an event, or a log (SPEC §17 SEC-06). It is deleted with the
    /// Job and the namespace rather than outliving the attempt.
    /// </summary>
    public static V1Secret AgentSecret(WorkspaceDesiredState desired)
    {
        ArgumentNullException.ThrowIfNull(desired);

        var secret = desired.AgentSecret
            ?? throw new InvalidOperationException("The desired state carries no attempt Secret to render.");
        var agent = desired.Agent
            ?? throw new InvalidOperationException("The attempt Secret must be rendered with the Job that references it.");

        return new V1Secret
        {
            ApiVersion = ApiVersion,
            Kind = "Secret",
            Type = "Opaque",
            Metadata = new V1ObjectMeta
            {
                Name = secret.Name,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWith(desired, AgentComponent, agent.LeaseEpoch),
            },
            StringData = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WorkspaceAgentEnvironment.AttemptTokenSecretKey] = secret.AttemptToken,
                [WorkspaceAgentEnvironment.InstallationTokenSecretKey] = secret.InstallationToken,
            },
        };
    }

    /// <summary>
    /// The Supervisor-only capability Secret. It is a separate object from the agent credential Secret, so the natural
    /// "mount this Secret" hand-over to the Supervisor cannot also hand the capability to the agent. The key is named by
    /// <see cref="WorkspaceAgentEnvironment.ControlSurfaceCapabilitySecretKey"/> so the future Supervisor container and
    /// this renderer cannot drift. SPEC §17 SEC-06, ADR-0045.
    /// </summary>
    public static V1Secret ControlSurfaceSecret(WorkspaceDesiredState desired)
    {
        ArgumentNullException.ThrowIfNull(desired);

        var secret = desired.ControlSurfaceSecret
            ?? throw new InvalidOperationException("The desired state carries no Supervisor capability Secret to render.");
        var agent = desired.Agent
            ?? throw new InvalidOperationException("The capability Secret must be rendered with the attempt Job that uses it.");

        return new V1Secret
        {
            ApiVersion = ApiVersion,
            Kind = "Secret",
            Type = "Opaque",
            Metadata = new V1ObjectMeta
            {
                Name = secret.Name,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWith(desired, "control-surface", agent.LeaseEpoch),
            },
            StringData = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [WorkspaceAgentEnvironment.ControlSurfaceCapabilitySecretKey] = secret.Capability,
            },
        };
    }

    /// <summary>
    /// The agent Job. One container, the operator's image, the attempt's workspace PVC mounted at the documented path,
    /// and the same hardened context the namespace enforces: non-root at the image's uid, no privilege escalation, every
    /// capability dropped, the runtime seccomp profile — and no ServiceAccount token, because an agent has no reason to
    /// talk to the API server and a token it cannot use is only a credential to steal (SPEC §17 SEC-02).
    /// </summary>
    /// <remarks>
    /// The environment is deliberately empty: the agent's credentials are the image's own concern (a mounted Secret, an
    /// attempt token the Supervisor presents), and a Worker that injected one here would be a second place they are kept.
    /// The Job is never restarted after success and never retried past its operator-set budget.
    /// </remarks>
    public static V1Job AgentJob(WorkspaceDesiredState desired)
    {
        ArgumentNullException.ThrowIfNull(desired);

        var agent = desired.Agent
            ?? throw new InvalidOperationException("The desired state carries no agent Job to render.");

        var container = new V1Container
        {
            Name = AgentContainerName,
            Image = agent.Image,
            ImagePullPolicy = "IfNotPresent",
            SecurityContext = new V1SecurityContext
            {
                RunAsNonRoot = true,
                RunAsUser = agent.RunAsUser,
                RunAsGroup = agent.RunAsUser,
                AllowPrivilegeEscalation = false,
                // The documented image writes its generated Pi config under /tmp and its git/gh state under $HOME, so a
                // read-only root filesystem would make its own entrypoint fail before the agent starts. The hardening
                // that is unconditional — non-root, no escalation, dropped capabilities, no service-account token — is applied here.
                ReadOnlyRootFilesystem = false,
                Capabilities = new V1Capabilities { Drop = ["ALL"] },
            },
            // The LimitRange's per-container defaults. Startup validation checks all four of them — requests and limits —
            // against the quota's matching totals, so a Job cannot be admitted-refused for exceeding it. A constant here
            // was a value the operator could not see (SPEC §16.8).
            Resources = new V1ResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new(agent.Resources.RequestsCpu),
                    [MemoryResource] = new(agent.Resources.RequestsMemory),
                },
                Limits = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new(agent.Resources.LimitsCpu),
                    [MemoryResource] = new(agent.Resources.LimitsMemory),
                },
            },
            VolumeMounts =
            [
                new V1VolumeMount { Name = "workspace", MountPath = agent.WorkspacePath },
            ],
            // The platform-owned variables plus the selected runtime's own. The installation token and the identifiers
            // are the platform's contract; the attempt credential, base URL, and model are the runtime's, so each runtime
            // supplies them from its own implementation rather than the shared contract naming one runtime's variables
            // (SPEC §16.7, §17 SEC-06, LLM-01). Proxy variables make git and gh take the only permitted path.
            Env = [],
        };

        foreach (var variable in PlatformEnvironment(agent))
        {
            container.Env.Add(variable);
        }

        var runtime = AgentRuntimeEnvironmentCatalog.Get(agent.Runtime);
        var context = new AgentRuntimeContext
        {
            SecretName = agent.SecretName,
            CredentialSecretKey = WorkspaceAgentEnvironment.AttemptTokenSecretKey,
            GatewayBaseUrl = agent.GatewayBaseUrl,
            Model = agent.Model,
            Instruction = agent.Instruction,
            ContextWindow = agent.ContextWindow,
            MaxOutputTokens = agent.MaxOutputTokens,
        };

        foreach (var variable in runtime.Environment(context))
        {
            container.Env.Add(ToEnvVar(variable));
        }

        if (!string.IsNullOrWhiteSpace(agent.Command))
        {
            container.Command = [agent.Command];
            // Kubernetes `command` replaces the image's ENTRYPOINT and discards its CMD, so the entrypoint's own subcommand
            // has to be carried here. Omitting it ran the entrypoint bare: it logged "starting:" with nothing after it,
            // exited 0, and the Job reported success while no agent ran (#117).
            // The runtime then appends what carries the instruction, so the text is the runtime's to deliver rather than a
            // second place that decides how a prompt is spelled.
            container.Args =
            [
                .. agent.Arguments,
                .. runtime.InstructionArguments(context),
            ];
        }

        return new V1Job
        {
            ApiVersion = "batch/v1",
            Kind = "Job",
            Metadata = new V1ObjectMeta
            {
                Name = agent.Name,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWith(desired, AgentComponent, agent.LeaseEpoch),
            },
            Spec = new V1JobSpec
            {
                BackoffLimit = agent.BackoffLimit,
                ActiveDeadlineSeconds = agent.ActiveDeadlineSeconds,
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta
                    {
                        Labels = LabelsWith(desired, AgentComponent, agent.LeaseEpoch),
                    },
                    Spec = new V1PodSpec
                    {
                        RestartPolicy = "Never",
                        // Explicit and below StopTimeout, so a normal graceful stop does not land exactly on the stop
                        // budget and turn every shutdown into a TimeoutException (SPEC §16.8).
                        TerminationGracePeriodSeconds = agent.TerminationGracePeriodSeconds,
                        // No API access for the workload, which is the whole point of a token-less ServiceAccount.
                        AutomountServiceAccountToken = false,
                        // A pull credential is referenced, never inlined: a private agent image needs one or the Pod sits
                        // in ImagePullBackOff with "failed to fetch anonymous token" (#117).
                        ImagePullSecrets = ImagePullSecrets(agent),
                        SecurityContext = new V1PodSecurityContext
                        {
                            RunAsNonRoot = true,
                            RunAsUser = agent.RunAsUser,
                            RunAsGroup = agent.RunAsUser,
                            FsGroup = agent.RunAsUser,
                            SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
                        },
                        Containers = [container],
                        Volumes =
                        [
                            new V1Volume
                            {
                                Name = "workspace",
                                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
                                {
                                    ClaimName = desired.WorkspacePvc.Name,
                                },
                            },
                        ],
                    },
                },
            },
        };
    }

    /// <summary>
    /// The Pod's pull Secrets, or <see langword="null"/> when the operator named none. Null rather than an empty list so the
    /// rendered manifest does not carry an empty <c>imagePullSecrets</c> that says "pulling was considered and refused".
    /// </summary>
    private static List<V1LocalObjectReference>? ImagePullSecrets(WorkspaceAgentSpec agent) =>
        string.IsNullOrWhiteSpace(agent.ImagePullSecret)
            ? null
            : [new V1LocalObjectReference { Name = agent.ImagePullSecret }];

    /// <summary>
    /// The variables whose meaning is the platform's: the repository credential, the attempt's identifiers, and the proxy
    /// the agent's git and gh calls must use. The attempt token and everything provider-specific come from the selected
    /// runtime (<see cref="IAgentRuntimeEnvironment"/>).
    /// </summary>
    private static IReadOnlyList<V1EnvVar> PlatformEnvironment(WorkspaceAgentSpec agent) =>
    [
        new V1EnvVar
        {
            Name = WorkspaceAgentEnvironment.InstallationToken,
            ValueFrom = SecretKey(agent.SecretName, WorkspaceAgentEnvironment.InstallationTokenSecretKey),
        },
        new V1EnvVar
        {
            Name = WorkspaceAgentEnvironment.RepositoryUrl,
            Value = agent.RepositoryUrl,
        },
        new V1EnvVar
        {
            Name = WorkspaceAgentEnvironment.RepositoryBranch,
            Value = agent.RepositoryBranch,
        },
        new V1EnvVar
        {
            Name = WorkspaceAgentEnvironment.TaskId,
            Value = agent.TaskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
        new V1EnvVar
        {
            Name = WorkspaceAgentEnvironment.RequirementsRevision,
            Value = agent.RequirementsRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
        new V1EnvVar { Name = WorkspaceAgentEnvironment.HttpProxy, Value = agent.ProxyUrl },
        new V1EnvVar { Name = WorkspaceAgentEnvironment.HttpsProxy, Value = agent.ProxyUrl },
        new V1EnvVar { Name = WorkspaceAgentEnvironment.NoProxy, Value = agent.NoProxy },
    ];

    /// <summary>
    /// One variable from the runtime contract. A credential is a Secret reference, never a literal, and the closed
    /// <see cref="AgentEnvironmentVariable"/> shape means a Secret-backed variable always names both its Secret and key.
    /// </summary>
    private static V1EnvVar ToEnvVar(AgentEnvironmentVariable variable)
    {
        ArgumentNullException.ThrowIfNull(variable);

        if (variable is { IsSecretBacked: true, SecretName: { } secretName, SecretKey: { } secretKey })
        {
            return new V1EnvVar { Name = variable.Name, ValueFrom = SecretKey(secretName, secretKey) };
        }

        return new V1EnvVar { Name = variable.Name, Value = variable.Value ?? string.Empty };
    }

    /// <summary>A Secret-backed environment value, so the Job names the credential but does not contain it.</summary>
    private static V1EnvVarSource SecretKey(string secretName, string key) => new()
    {
        SecretKeyRef = new V1SecretKeySelector
        {
            Name = secretName,
            Key = key,
            Optional = false,
        },
    };

    /// <summary>
    /// The base labels, a component, and the lease epoch the object belongs to. The epoch is a label so a reader can tell
    /// two attempts at the same work apart without parsing the name (SPEC §11.3).
    /// </summary>
    private static Dictionary<string, string> LabelsWith(WorkspaceDesiredState desired, string component, long leaseEpoch)
    {
        var labels = LabelsWithComponent(desired, component);
        labels["boundwright.io/lease-epoch"] = leaseEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return labels;
    }

    /// <summary>The base labels plus a component, so a query can tell the PVC from the quota without a name match.</summary>
    private static Dictionary<string, string> LabelsWithComponent(WorkspaceDesiredState desired, string component)
    {
        var labels = new Dictionary<string, string>(desired.Labels)
        {
            ["app.kubernetes.io/component"] = component,
        };

        return labels;
    }
}
