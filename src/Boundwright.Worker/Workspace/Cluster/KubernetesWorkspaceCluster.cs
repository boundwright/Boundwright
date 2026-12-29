using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Boundwright.Worker.Workspace.Cluster;

/// <summary>
/// The real <see cref="IWorkspaceCluster"/>: applies the fixed template to a cluster through the Kubernetes
/// API and deletes an attempt namespace. It creates and corrects a namespace, its token-less default
/// ServiceAccount, a PVC, a quota, a limit range, two network policies, and — when the operator enables a runtime —
/// the attempt Job and its purpose-built Secret for the current lease epoch. Nothing else can come from this path,
/// because there is no operation here that takes an arbitrary object. SPEC §16.7, §16.8, §17 SEC-02, SEC-03, SEC-06,
/// ADR-0028.
/// </summary>
/// <remarks>
/// Two properties this type is responsible for:
/// <list type="number">
/// <item><b>Idempotent apply.</b> Each object is read, created when missing, and replaced with the desired
/// one when it differs, so a retry or a second pass at the same epoch converges instead of duplicating. A
/// namespace whose Pod Security labels were edited is corrected, not left that way (SPEC §16.8).</item>
/// <item><b>Authority is proved, not assumed.</b> A 403 or 401 on any call surfaces as
/// <see cref="WorkspaceAuthorityDeniedException"/>, which the reconciler turns into "mark unready, take no
/// work". Nothing falls back to an existing namespace or a wider scope (SPEC §19, ADR-0028).</item>
/// </list>
/// There is no method here that applies an arbitrary manifest, so no code path can turn a request field into a
/// PodSpec, a Secret, or a privileged container.
/// </remarks>
public sealed class KubernetesWorkspaceCluster : IWorkspaceCluster
{
    private const string FieldManager = "boundwright-worker";

    private static readonly TimeSpan StopPollInterval = TimeSpan.FromSeconds(1);

    private readonly IKubernetes client;
    private readonly string platformNamespace;
    private readonly string? storageClass;
    private readonly string reclaimPolicy;
    private readonly TimeSpan stopTimeout;
    private readonly ILogger<KubernetesWorkspaceCluster> logger;

    public KubernetesWorkspaceCluster(
        IKubernetes client,
        WorkspaceOptions options,
        ILogger<KubernetesWorkspaceCluster> logger)
    {
        this.client = client;
        // The namespace the Worker itself runs in, where an operator creates the pull Secret: it is the one namespace that
        // exists before any claim, so it is the only place a per-attempt namespace can copy one from.
        platformNamespace = options.PlatformNamespace;
        this.storageClass = options.StorageClass;
        this.reclaimPolicy = options.ReclaimPolicy;
        this.stopTimeout = options.StopTimeout;
        this.logger = logger;
    }

    /// <summary>
    /// Builds the client from the in-cluster configuration, or from the kubeconfig when running outside one.
    /// A Worker with workspace provisioning enabled that cannot build a client refuses to start rather than
    /// looking healthy while unable to provision (SPEC §19, ADR-0028).
    /// </summary>
    public static IKubernetes CreateClient() => new Kubernetes(Configuration());

    /// <summary>
    /// The client configuration, with a request timeout.
    /// </summary>
    /// <remarks>
    /// A <c>Kubernetes</c> with no timeout uses the default <see cref="System.Net.Http.HttpClient"/> timeout of 100
    /// seconds, and a cluster call that hangs then looks like a cancellation with no reason attached — the failure the
    /// local install hit as <c>TaskCanceledException</c> on the first namespace read, with the run stuck in
    /// <c>Starting</c> and the lease heartbeating forever. A bounded timeout turns that into a retry the loop already
    /// handles (SPEC §19 LC-09). Thirty seconds is longer than any create or replace this Worker makes and shorter than
    /// the lease heartbeat, so a hung call cannot outlive the hold it is serving.
    /// </remarks>
    public static KubernetesClientConfiguration Configuration()
    {
        var configuration = KubernetesClientConfiguration.IsInCluster()
            ? KubernetesClientConfiguration.InClusterConfig()
            : KubernetesClientConfiguration.BuildDefaultConfig();

        configuration.HttpClientTimeout = TimeSpan.FromSeconds(30);
        return configuration;
    }

    public async Task ApplyAsync(WorkspaceDesiredState desired, WorkspaceFence fence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(fence);

        await EnsureNamespaceAsync(desired, cancellationToken);

        var ns = desired.Namespace;

        await EnsureAsync(
            WorkspaceObjectRenderer.ServiceAccount(desired),
            read: () => client.CoreV1.ReadNamespacedServiceAccountAsync(
                desired.ServiceAccount.Name, ns, pretty: null, cancellationToken),
            create: o => client.CoreV1.CreateNamespacedServiceAccountAsync(
                (V1ServiceAccount)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: o => client.CoreV1.ReplaceNamespacedServiceAccountAsync(
                (V1ServiceAccount)o, desired.ServiceAccount.Name, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

        await CheckFenceAsync(fence, cancellationToken);

        // Create-or-read, never replace. A bound PVC's spec is immutable: the API server has written volumeName into it,
        // and a replace that omits that field is refused with 422, so a converge pass would fail forever on a workspace
        // that is already correct. The claim's size is fixed at creation by the template, so a mismatch is a change to
        // the attempt's shape rather than something to correct in place — the read is the convergence (SPEC §16.8).
        await EnsureAsync(
            WorkspaceObjectRenderer.WorkspacePvc(desired),
            read: () => client.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(
                desired.WorkspacePvc.Name, ns, pretty: null, cancellationToken),
            create: o => client.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(
                (V1PersistentVolumeClaim)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: _ => Task.CompletedTask);

        await CheckFenceAsync(fence, cancellationToken);

        await EnsureAsync(
            WorkspaceObjectRenderer.ResourceQuota(desired),
            read: () => client.CoreV1.ReadNamespacedResourceQuotaAsync(
                desired.Quota.Name, ns, pretty: null, cancellationToken),
            create: o => client.CoreV1.CreateNamespacedResourceQuotaAsync(
                (V1ResourceQuota)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: o => client.CoreV1.ReplaceNamespacedResourceQuotaAsync(
                (V1ResourceQuota)o, desired.Quota.Name, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

        await CheckFenceAsync(fence, cancellationToken);

        await EnsureAsync(
            WorkspaceObjectRenderer.LimitRange(desired),
            read: () => client.CoreV1.ReadNamespacedLimitRangeAsync(
                desired.LimitRange.Name, ns, pretty: null, cancellationToken),
            create: o => client.CoreV1.CreateNamespacedLimitRangeAsync(
                (V1LimitRange)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: o => client.CoreV1.ReplaceNamespacedLimitRangeAsync(
                (V1LimitRange)o, desired.LimitRange.Name, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

        await CheckFenceAsync(fence, cancellationToken);

        await EnsureAsync(
            WorkspaceObjectRenderer.DefaultDenyPolicy(desired),
            read: () => client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
                desired.Network.DefaultDenyPolicyName, ns, pretty: null, cancellationToken),
            create: o => client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                (V1NetworkPolicy)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: o => client.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                (V1NetworkPolicy)o, desired.Network.DefaultDenyPolicyName, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

        await CheckFenceAsync(fence, cancellationToken);

        await EnsureAsync(
            WorkspaceObjectRenderer.AllowPolicy(desired),
            read: () => client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
                desired.Network.AllowPolicyName, ns, pretty: null, cancellationToken),
            create: o => client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                (V1NetworkPolicy)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
            replace: o => client.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                (V1NetworkPolicy)o, desired.Network.AllowPolicyName, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

        if (desired.Agent is { } agent)
        {
            await CheckFenceAsync(fence, cancellationToken);
            await EnsureAsync(
                WorkspaceObjectRenderer.AgentSecret(desired),
                read: () => client.CoreV1.ReadNamespacedSecretAsync(
                    agent.SecretName, ns, pretty: null, cancellationToken),
                create: o => client.CoreV1.CreateNamespacedSecretAsync(
                    (V1Secret)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
                replace: o => client.CoreV1.ReplaceNamespacedSecretAsync(
                    (V1Secret)o, agent.SecretName, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));

            if (!string.IsNullOrWhiteSpace(agent.ImagePullSecret))
            {
                // The pull Secret the operator created lives in the Worker's own namespace, because that is the one that
                // exists before a claim; the attempt's Pod can only reference a Secret in its own namespace. Copying it
                // here is what makes a private agent image pullable at all, and it is deleted with the namespace (SPEC
                // §17 SEC-06). A missing source Secret is a refusal rather than a Pod in ImagePullBackOff with a
                // misleading "failed to fetch anonymous token" (#117).
                await CheckFenceAsync(fence, cancellationToken);
                await EnsureAsync(
                    await RenderImagePullSecretAsync(agent.ImagePullSecret, ns, cancellationToken),
                    read: () => client.CoreV1.ReadNamespacedSecretAsync(
                        agent.ImagePullSecret, ns, pretty: null, cancellationToken),
                    create: o => client.CoreV1.CreateNamespacedSecretAsync(
                        (V1Secret)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
                    replace: o => client.CoreV1.ReplaceNamespacedSecretAsync(
                        (V1Secret)o, agent.ImagePullSecret, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));
            }

            if (desired.ControlSurfaceSecret is { } capability)
            {
                // Separate from the credential Secret on purpose: the Supervisor may be given this one without handing
                // the capability to the agent container (ADR-0045).
                await CheckFenceAsync(fence, cancellationToken);
                await EnsureAsync(
                    WorkspaceObjectRenderer.ControlSurfaceSecret(desired),
                    read: () => client.CoreV1.ReadNamespacedSecretAsync(
                        capability.Name, ns, pretty: null, cancellationToken),
                    create: o => client.CoreV1.CreateNamespacedSecretAsync(
                        (V1Secret)o, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken),
                    replace: o => client.CoreV1.ReplaceNamespacedSecretAsync(
                        (V1Secret)o, capability.Name, ns, dryRun: null, fieldManager: FieldManager, fieldValidation: null, pretty: null, cancellationToken));
            }

            await CheckFenceAsync(fence, cancellationToken);
            await EnsureAgentJobAsync(desired, agent, ns, cancellationToken);
        }
    }

    /// <summary>
    /// The image-pull Secret, copied from the Worker's namespace into the attempt namespace. The data is copied verbatim and
    /// only the metadata is rebuilt, so the credential never becomes a literal in a manifest and the copy cannot carry the
    /// source's labels or owner references into another namespace. A source Secret that does not exist is a refusal: an
    /// attempt admitted with a pull Secret that is not there is a Pod that retries ImagePullBackOff forever.
    /// </summary>
    private async Task<V1Secret> RenderImagePullSecretAsync(
        string name, string ns, CancellationToken cancellationToken)
    {
        V1Secret source;
        try
        {
            source = await client.CoreV1.ReadNamespacedSecretAsync(name, platformNamespace, pretty: null, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"The agent image-pull Secret '{name}' does not exist in '{platformNamespace}'. Create it there, or unset "
                + $"Worker:Workspace:Agent:ImagePullSecret for an anonymously pullable image (SPEC §17 SEC-06).");
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"read the image-pull Secret '{name}' in '{platformNamespace}'", ex);
        }

        return new V1Secret
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Type = source.Type,
            Metadata = new V1ObjectMeta
            {
                Name = name,
                NamespaceProperty = ns,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["app.kubernetes.io/component"] = "agent-image-pull",
                },
            },
            Data = source.Data,
        };
    }

    /// <summary>
    /// Ensure this epoch's Job exists. The name carries the lease epoch, so a requeued run at a higher epoch addresses a
    /// different Job and starts a fresh attempt, while a pass within the same epoch reads the Job it created and creates
    /// nothing. A <c>Failed</c> Job at the current epoch is left alone: its attempt is over and the Worker reports that
    /// terminal observation to the Control Plane. Recreating it here restarted a failing agent on every reconcile pass
    /// (SPEC §16.7, §11.3, ADR-0028).
    /// </summary>
    private async Task EnsureAgentJobAsync(
        WorkspaceDesiredState desired,
        WorkspaceAgentSpec agent,
        string ns,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.BatchV1.ReadNamespacedJobAsync(agent.Name, ns, pretty: null, cancellationToken);
            return;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            // Create it below.
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"read the attempt Job '{agent.Name}'", ex);
        }

        try
        {
            await client.BatchV1.CreateNamespacedJobAsync(
                WorkspaceObjectRenderer.AgentJob(desired),
                ns,
                dryRun: null,
                fieldManager: FieldManager,
                fieldValidation: null,
                pretty: null,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.Conflict)
        {
            // A concurrent pass created it; the next pass reads the live Job.
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"create the attempt Job '{agent.Name}'", ex);
        }
    }

    public async Task DeleteAsync(string workspaceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        try
        {
            // Foreground so the namespace is not reported gone while its children are still terminating.
            // A namespace already gone is success: a reclaim a previous pass completed is not restarted.
            await client.CoreV1.DeleteNamespaceAsync(
                workspaceId,
                body: null,
                dryRun: null,
                gracePeriodSeconds: null,
                ignoreStoreReadErrorWithClusterBreakingPotential: null,
                orphanDependents: null,
                propagationPolicy: "Foreground",
                pretty: null,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Workspace namespace {Namespace} is already gone.", workspaceId);
            }
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"delete namespace '{workspaceId}'", ex);
        }
    }

    public async Task StopAsync(string attemptId, long leaseEpoch, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseEpoch);

        var ns = AttemptWorkspaceNames.Namespace(attemptId);
        var jobName = AttemptWorkspaceNames.AgentJob(attemptId, leaseEpoch);
        var secretName = AttemptWorkspaceNames.AgentSecret(attemptId, leaseEpoch);
        var capabilitySecretName = AttemptWorkspaceNames.ControlSurfaceSecret(attemptId, leaseEpoch);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(stopTimeout);

        try
        {
            // Delete both credentials first. A running container already has its environment, so this is safe, and it
            // means neither the agent tokens nor the Supervisor capability can outlive a Job wait that consumes the whole
            // timeout budget (SPEC §17 SEC-06, ADR-0045).
            await DeleteSecretAsync(secretName, ns, timeout.Token);
            await DeleteSecretAsync(capabilitySecretName, ns, timeout.Token);
            await DeleteJobAsync(jobName, ns, timeout.Token);
            await WaitForJobGoneAsync(jobName, ns, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The attempt Job '{jobName}' in namespace '{ns}' was not gone within {stopTimeout}. A new holder must not find the old Pod alive (SPEC §16.8, §19).");
        }
    }

    public async Task<WorkspaceAgentJobStatus> ObserveAgentJobAsync(
        string attemptId,
        long leaseEpoch,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseEpoch);

        var ns = AttemptWorkspaceNames.Namespace(attemptId);
        var jobName = AttemptWorkspaceNames.AgentJob(attemptId, leaseEpoch);

        V1Job job;
        try
        {
            job = await client.BatchV1.ReadNamespacedJobAsync(jobName, ns, pretty: null, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            // Provisioning and Job creation are separate API operations. Not found is therefore still a startup state,
            // not a failed run.
            return WorkspaceAgentJobStatus.Pending();
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"read the attempt Job '{jobName}'", ex);
        }

        var status = job.Status;
        if (status?.Failed > 0)
        {
            return WorkspaceAgentJobStatus.Failed(JobDetail(status, "Job reported failed pods."));
        }

        if (status?.Conditions?.Any(condition => string.Equals(condition.Type, "Failed", StringComparison.OrdinalIgnoreCase)) == true)
        {
            return WorkspaceAgentJobStatus.Failed(JobDetail(status, "Job reported a failed condition."));
        }

        if (status?.Succeeded > 0
            || status?.Conditions?.Any(condition => string.Equals(condition.Type, "Complete", StringComparison.OrdinalIgnoreCase)) == true)
        {
            return WorkspaceAgentJobStatus.Succeeded(JobDetail(status, "Job completed."));
        }

        return WorkspaceAgentJobStatus.Running();
    }

    private static string JobDetail(V1JobStatus status, string fallback)
    {
        var condition = status.Conditions?.LastOrDefault(condition =>
            string.Equals(condition.Type, "Failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(condition.Type, "Complete", StringComparison.OrdinalIgnoreCase));

        return string.Join(
            " ",
            new[] { condition?.Reason, condition?.Message, fallback }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private async Task DeleteJobAsync(string jobName, string ns, CancellationToken cancellationToken)
    {
        try
        {
            await client.BatchV1.DeleteNamespacedJobAsync(
                jobName,
                ns,
                body: null,
                dryRun: null,
                gracePeriodSeconds: null,
                orphanDependents: null,
                propagationPolicy: "Foreground",
                pretty: null,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            // The namespace or Job is already gone; a previous stop or cleanup got there first.
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"stop attempt Job '{jobName}'", ex);
        }
    }

    private async Task WaitForJobGoneAsync(string jobName, string ns, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await client.BatchV1.ReadNamespacedJobAsync(jobName, ns, pretty: null, cancellationToken);
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
            {
                return;
            }
            catch (HttpOperationException ex) when (IsDenied(ex))
            {
                throw Denied($"confirm attempt Job '{jobName}' is gone", ex);
            }

            await Task.Delay(StopPollInterval, cancellationToken);
        }
    }

    private async Task DeleteSecretAsync(string secretName, string ns, CancellationToken cancellationToken)
    {
        try
        {
            await client.CoreV1.DeleteNamespacedSecretAsync(
                secretName,
                ns,
                body: null,
                dryRun: null,
                gracePeriodSeconds: null,
                orphanDependents: null,
                propagationPolicy: "Foreground",
                pretty: null,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            // Already gone with the namespace or a previous stop.
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"delete attempt Secret '{secretName}'", ex);
        }
    }

    /// <summary>
    /// Asks the API server, as this ServiceAccount, whether it may create and delete namespaces and create the
    /// objects a namespace holds. A SelfSubjectAccessReview is the API's own answer rather than a list call
    /// that happens to succeed at the moment; the Worker claims nothing until it passes (SPEC §19, ADR-0028).
    /// </summary>
    public async Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken)
    {
        // Namespace creation is cluster-scoped and native RBAC cannot constrain it to a name prefix, so the
        // question is exactly "may this identity create/delete namespaces at all" (docs/architecture/
        // infrastructure-management.md §10). If it may, the per-namespace objects are next.
        foreach (var permission in RequiredPermissions)
        {
            V1SelfSubjectAccessReview? review;
            try
            {
                review = await client.AuthorizationV1.CreateSelfSubjectAccessReviewAsync(
                    new V1SelfSubjectAccessReview
                    {
                        ApiVersion = "authorization.k8s.io/v1",
                        Kind = "SelfSubjectAccessReview",
                        Spec = new V1SelfSubjectAccessReviewSpec
                        {
                            ResourceAttributes = new V1ResourceAttributes
                            {
                                Verb = permission.Verb,
                                Group = permission.Group,
                                Resource = permission.Resource,
                                // Empty for a namespaced resource asks "in every namespace", which is the
                                // question a dynamically-named attempt namespace needs: the namespace does not
                                // exist yet, so it cannot be named in the review. A grant scoped to one namespace
                                // would answer no here, which is the honest refusal (SPEC §19, ADR-0028).
                                NamespaceProperty = permission.Namespace,
                            },
                        },
                    },
                    dryRun: null,
                    fieldManager: FieldManager,
                    fieldValidation: null,
                    pretty: null,
                    cancellationToken: cancellationToken);
            }
            catch (HttpOperationException ex)
            {
                return $"the API server could not answer a SelfSubjectAccessReview ({ex.Response?.StatusCode} {ex.Response?.ReasonPhrase}).";
            }

            if (review?.Status?.Allowed is not true)
            {
                return $"this Worker may not {permission.Verb} {permission.Resource}; it must not take work it cannot provision (SPEC §19, ADR-0028).";
            }
        }

        // The reclaim policy is a StorageClass property, not a PVC field, so the only way to honour the
        // configured one is to read the class and refuse when it disagrees. A mismatch would silently reclaim
        // (or preserve) a workspace against the operator's configured intent (SPEC §16.8, LC-13).
        return await CheckStorageClassAsync(reclaimPolicy, cancellationToken);
    }

    /// <summary>
    /// The StorageClass the workspace PVC uses must exist and carry the configured reclaim policy. A missing
    /// class would take a cluster default nobody chose; a class with a different policy would reclaim or
    /// preserve the workspace against the operator's setting. SPEC §16.8.
    /// </summary>
    private async Task<string?> CheckStorageClassAsync(string configuredReclaimPolicy, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            return "Worker:Workspace:StorageClass is not set, so the PVC would take a cluster default nobody chose (SPEC §16.8).";
        }

        V1StorageClass? storage;
        try
        {
            storage = await client.StorageV1.ReadStorageClassAsync(storageClass, pretty: null, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            return $"StorageClass '{storageClass}' does not exist (SPEC §16.8).";
        }
        catch (HttpOperationException ex)
        {
            return $"StorageClass '{storageClass}' could not be read ({ex.Response?.StatusCode} {ex.Response?.ReasonPhrase}).";
        }

        var actual = storage.ReclaimPolicy ?? "Delete";
        return actual == configuredReclaimPolicy
            ? null
            : $"StorageClass '{storageClass}' reclaims with '{actual}', not the configured '{configuredReclaimPolicy}' (SPEC §16.8).";
    }

    // The vocabulary the permission list and a test share. A verb or resource misspelt in one entry is a permission the
    // probe asks for and the Role does not grant, which looks like a cluster refusal rather than the typo it is.
    private const string CoreGroup = "";
    private const string NetworkingGroup = "networking.k8s.io";
    private const string BatchGroup = "batch";
    private const string VerbGet = "get";
    private const string VerbCreate = "create";
    private const string VerbUpdate = "update";
    private const string VerbDelete = "delete";
    private const string ResourceNamespaces = "namespaces";
    private const string ResourceServiceAccounts = "serviceaccounts";
    private const string ResourcePersistentVolumeClaims = "persistentvolumeclaims";
    private const string ResourceResourceQuotas = "resourcequotas";
    private const string ResourceLimitRanges = "limitranges";
    private const string ResourceNetworkPolicies = "networkpolicies";
    private const string ResourceJobs = "jobs";
    private const string ResourceSecrets = "secrets";

    /// <summary>
    /// The namespace a namespaced review asks about: empty, which a <c>SelfSubjectAccessReview</c> reads as every namespace.
    /// The attempt namespace does not exist yet when the probe runs, so it cannot be named.
    /// </summary>
    private const string Namespaced = "";

    // Every verb the apply and the delete actually call: the apply reads each object (`get`), creates it when
    // missing (`create`), and replaces it when present (`update`); the delete removes the namespace (`delete`).
    // Leaving out `get` or `update` would pass the startup probe and then refuse the first claim with a 403 that
    // looks like missing authority, which is exactly the operator surprise this probe exists to prevent.
    private static readonly RequiredPermission[] RequiredPermissions =
    [
        new(CoreGroup, VerbGet, ResourceNamespaces, null),
        new(CoreGroup, VerbCreate, ResourceNamespaces, null),
        new(CoreGroup, VerbUpdate, ResourceNamespaces, null),
        new(CoreGroup, VerbDelete, ResourceNamespaces, null),
        new(CoreGroup, VerbGet, ResourceServiceAccounts, Namespaced),
        new(CoreGroup, VerbCreate, ResourceServiceAccounts, Namespaced),
        new(CoreGroup, VerbUpdate, ResourceServiceAccounts, Namespaced),
        new(CoreGroup, VerbGet, ResourcePersistentVolumeClaims, Namespaced),
        new(CoreGroup, VerbCreate, ResourcePersistentVolumeClaims, Namespaced),
        new(CoreGroup, VerbUpdate, ResourcePersistentVolumeClaims, Namespaced),
        new(CoreGroup, VerbGet, ResourceResourceQuotas, Namespaced),
        new(CoreGroup, VerbCreate, ResourceResourceQuotas, Namespaced),
        new(CoreGroup, VerbUpdate, ResourceResourceQuotas, Namespaced),
        new(CoreGroup, VerbGet, ResourceLimitRanges, Namespaced),
        new(CoreGroup, VerbCreate, ResourceLimitRanges, Namespaced),
        new(CoreGroup, VerbUpdate, ResourceLimitRanges, Namespaced),
        new(NetworkingGroup, VerbGet, ResourceNetworkPolicies, Namespaced),
        new(NetworkingGroup, VerbCreate, ResourceNetworkPolicies, Namespaced),
        new(NetworkingGroup, VerbUpdate, ResourceNetworkPolicies, Namespaced),
        // The credential and capability Secrets are written before the Job and removed with it, so the Pod has what it
        // needs and the namespace keeps neither after the attempt (SPEC §17 SEC-06, ADR-0045).
        new(CoreGroup, VerbGet, ResourceSecrets, Namespaced),
        new(CoreGroup, VerbCreate, ResourceSecrets, Namespaced),
        new(CoreGroup, VerbUpdate, ResourceSecrets, Namespaced),
        new(CoreGroup, VerbDelete, ResourceSecrets, Namespaced),
        // The attempt Job. Created and read once per epoch to converge, then deleted and awaited when the lease ends,
        // the run finishes, or the Worker shuts down (SPEC §16.8, §19).
        new(BatchGroup, VerbGet, ResourceJobs, Namespaced),
        new(BatchGroup, VerbCreate, ResourceJobs, Namespaced),
        new(BatchGroup, VerbDelete, ResourceJobs, Namespaced),
    ];

    /// <summary>One permission the reconcile path needs, as a SelfSubjectAccessReview asks for it.</summary>
    private sealed record RequiredPermission(string Group, string Verb, string Resource, string? Namespace);

    /// <summary>
    /// Stops the apply when the lease fence reports the run is no longer held, before the next object group.
    /// A partial apply is safe: the template is deterministic and idempotent, so the new holder reconciles
    /// the same namespace at a higher epoch. Continuing is not safe — it is work the platform no longer
    /// authorized (SPEC §11.3).
    /// </summary>
    private static async Task CheckFenceAsync(WorkspaceFence fence, CancellationToken cancellationToken)
    {
        if (!await fence(cancellationToken))
        {
            throw new WorkspaceFencedException();
        }
    }

    private async Task EnsureNamespaceAsync(WorkspaceDesiredState desired, CancellationToken cancellationToken)
    {
        V1Namespace? existing;
        try
        {
            existing = await client.CoreV1.ReadNamespaceAsync(desired.Namespace, pretty: null, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            existing = null;
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"read namespace '{desired.Namespace}'", ex);
        }

        if (existing is null)
        {
            try
            {
                await client.CoreV1.CreateNamespaceAsync(
                    WorkspaceObjectRenderer.Namespace(desired),
                    dryRun: null,
                    fieldManager: FieldManager,
                    fieldValidation: null,
                    pretty: null,
                    cancellationToken: cancellationToken);
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.Conflict)
            {
                // Lost a create race with a concurrent pass; the winner's namespace exists and a later pass
                // corrects its labels. Converge rather than fail.
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Namespace {Namespace} was created concurrently; it stands.", desired.Namespace);
                }
            }
            catch (HttpOperationException ex) when (IsDenied(ex))
            {
                throw Denied($"create namespace '{desired.Namespace}'", ex);
            }

            return;
        }

        // An existing namespace is adopted only if it is this attempt's. With the digest in the name a
        // collision should be impossible, but the check is the second line of defense: rewriting the labels of
        // a namespace that belongs to another attempt would take it over and, once a Job exists in it, mix two
        // attempts' data. Refusing is the fail-closed answer — the run stops rather than sharing (SPEC §17,
        // ADR-0028).
        var labels = existing.Metadata?.Labels;
        var adoption = WorkspaceAdoption.Decide(desired, labels);
        if (adoption.Decision is AdoptionDecision.Refuse)
        {
            throw new WorkspaceAuthorityDeniedException(
                $"Namespace '{desired.Namespace}' already belongs to attempt '{adoption.ExistingAttemptId}', not '{desired.Labels[WorkspaceAdoption.AttemptIdLabel]}'. " +
                "The Worker must not adopt another attempt's namespace (SPEC §17, ADR-0028).");
        }

        if (!WorkspaceLabelsDiffer.From(desired, existing.Metadata?.Labels).NeedsCorrection)
        {
            return;
        }

        // Correct the namespace's labels in place. A missing or downgraded Pod Security label is the silent
        // relaxation the template exists to prevent, so the namespace is corrected rather than left as found.
        // The desired keys overwrite theirs and unrelated labels are preserved. SPEC §16.8, §17 SEC-02.
        existing.Metadata ??= new V1ObjectMeta { Name = desired.Namespace };
        existing.Metadata.Labels ??= new Dictionary<string, string>();
        foreach (var (key, value) in desired.Labels)
        {
            existing.Metadata.Labels[key] = value;
        }

        try
        {
            await client.CoreV1.ReplaceNamespaceAsync(
                existing,
                desired.Namespace,
                dryRun: null,
                fieldManager: FieldManager,
                fieldValidation: null,
                pretty: null,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied($"correct labels of namespace '{desired.Namespace}'", ex);
        }
    }

    /// <summary>
    /// Read, then create when missing or replace with the desired object. The read is what makes the apply
    /// idempotent; the desired object always wins, so a retry converges on the template rather than on what a
    /// previous, partial pass left.
    /// </summary>
    private async Task EnsureAsync<T>(
        T wanted,
        Func<Task<T>> read,
        Func<object, Task> create,
        Func<object, Task> replace)
    {
        try
        {
            await read();
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode is HttpStatusCode.NotFound)
        {
            try
            {
                await create(wanted!);
            }
            catch (HttpOperationException ex2) when (ex2.Response?.StatusCode is HttpStatusCode.Conflict)
            {
                // A concurrent pass created it; the next pass reconciles the contents.
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex2, "A workspace object was created concurrently during apply; it stands.");
                }
            }
            catch (HttpOperationException ex2) when (IsDenied(ex2))
            {
                throw Denied("create a workspace object", ex2);
            }

            return;
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied("read a workspace object", ex);
        }

        try
        {
            await replace(wanted!);
        }
        catch (HttpOperationException ex) when (IsDenied(ex))
        {
            throw Denied("replace a workspace object", ex);
        }
    }

    private static bool IsDenied(HttpOperationException exception) => KubernetesRefusal.IsAuthorityDenied(exception);

    private static WorkspaceAuthorityDeniedException Denied(string operation, HttpOperationException inner) =>
        new(
            $"The cluster refused to {operation}: {(int?)inner.Response?.StatusCode} {inner.Response?.ReasonPhrase}. " +
            "The Worker must not fall back to another namespace or a broader scope; it marks itself unready and takes no new work (SPEC §19, ADR-0028).",
            inner);
}
