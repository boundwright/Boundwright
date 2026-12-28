using Boundwright.Worker.Runtime;
using Boundwright.Worker.Workspace;
using k8s.Models;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The attempt Job and its purpose-built Secret. The assertions are the security properties the example Pod documents
/// and the namespace enforces — non-root at the image's uid, no ServiceAccount token, no privilege escalation, the
/// runtime seccomp profile, the workspace on the attempt's own PVC — plus the credential hand-over: the two tokens are
/// Secret references, the Job names exactly the documented environment, and the outer fuse follows the run deadline
/// (SPEC §16.8, §17 SEC-02, SEC-06, ADR-0028).
/// </summary>
public sealed class WorkspaceAgentJobTests
{
    private const string Image = "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:0000000000000000000000000000000000000000000000000000000000000000";
    private const string AttemptToken = "attempt-token-plaintext";
    private const string InstallationToken = "ghs_installation_token_plaintext";
    private const string ControlCapability = "control-surface-capability-plaintext";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private const string Model = "deepseek-v4.1-flash:cloud";

    private static WorkspaceAgentOptions AgentEnabled() => new()
    {
        Enabled = true,
        Image = Image,
        Model = Model,
    };

    private static WorkspaceOptions Workspace() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        EgressProxy = new WorkspaceEgressProxyOptions
        {
            Namespace = "platform",
            Port = 3128,
            Url = "http://boundwright-egress.platform.svc.cluster.local:3128",
            NoProxy = "localhost,127.0.0.1,llm-gateway.platform.svc.cluster.local",
        },
        Gateway = new WorkspaceGatewayOptions
        {
            Namespace = "llm-gateway",
            Port = 8080,
            BaseUrl = "http://llm-gateway.llm-gateway.svc.cluster.local:8080/v1",
        },
        Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
    };

    private static WorkerLease Lease(long epoch = 1) => new(
        LeaseId: 1,
        RunId: 7,
        LeaseEpoch: epoch,
        ExpiresAt: Now.AddSeconds(60),
        AttemptToken: AttemptToken,
        AttemptId: "attempt-agent",
        TaskId: 42,
        RequirementsRevision: 3,
        RepositoryUrl: "https://github.com/boundwright/boundwright.git",
        Branch: "task/118",
        Instruction: "Make the change and reply.",
        InstallationToken: InstallationToken,
        Deadline: Now.AddMinutes(90),
        ControlSurfaceToken: ControlCapability);

    private static WorkspaceDesiredState Desired(WorkspaceAgentOptions? agent = null, long epoch = 1) =>
        new WorkspaceTemplate(Workspace(), agent ?? AgentEnabled()).Render(Lease(epoch), Now);

    [Fact]
    public void NoAgentIsRenderedWhenTheRuntimeIsNotEnabled()
    {
        // A namespace-only Worker is the existing behaviour: enabling workspace provisioning must not start an image.
        Assert.Null(Desired(new WorkspaceAgentOptions()).Agent);
    }

    [Fact]
    public void TheJobIsNamedFromTheAttemptAndEpoch_SoARequeueIsANewJob()
    {
        // Within one epoch the name is the same, so a reconcile pass reads the Job it created. A higher epoch is a new
        // attempt at the same work and must start a new Job, not read the dead one (SPEC §11.3).
        var first = WorkspaceObjectRenderer.AgentJob(Desired());
        var again = WorkspaceObjectRenderer.AgentJob(Desired());
        var requeued = WorkspaceObjectRenderer.AgentJob(Desired(epoch: 2));

        Assert.Equal(AttemptWorkspaceNames.AgentJob("attempt-agent", 1), first.Metadata.Name);
        Assert.Equal(first.Metadata.Name, again.Metadata.Name);
        Assert.NotEqual(first.Metadata.Name, requeued.Metadata.Name);
        Assert.Equal("2", requeued.Metadata.Labels["boundwright.io/lease-epoch"]);
    }

    [Fact]
    public void TheJobRunsTheConfiguredImageAsNonRootWithNoServiceAccountToken()
    {
        var job = WorkspaceObjectRenderer.AgentJob(Desired());
        var pod = job.Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.Equal(Image, container.Image);
        Assert.False(pod.AutomountServiceAccountToken);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal(10001, pod.SecurityContext.RunAsUser);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);
        Assert.Equal(20, pod.TerminationGracePeriodSeconds);

        Assert.True(container.SecurityContext.RunAsNonRoot);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
    }

    [Fact]
    public void TheJobMountsTheAttemptsOwnWorkspaceAndNothingElse()
    {
        var desired = Desired();
        var job = WorkspaceObjectRenderer.AgentJob(desired);
        var claim = Assert.Single(job.Spec.Template.Spec.Volumes);
        var mount = Assert.Single(Assert.Single(job.Spec.Template.Spec.Containers).VolumeMounts);

        Assert.Equal("workspace", claim.Name);
        Assert.Equal(desired.WorkspacePvc.Name, claim.PersistentVolumeClaim.ClaimName);
        Assert.Equal(desired.Agent!.WorkspacePath, mount.MountPath);
        Assert.Null(claim.HostPath);
    }

    [Fact]
    public void TheJobEnvironmentIsExactlyTheCredentialsIdentifiersAndNetworkSettings()
    {
        // The acceptance set is closed: two Secret references, task/revision ids, and the proxy/base-URL settings. No
        // upstream model key, no App private key, and no provider-specific extra (SPEC §17 SEC-06, SEC-03).
        var container = Assert.Single(WorkspaceObjectRenderer.AgentJob(Desired()).Spec.Template.Spec.Containers);
        var env = container.Env.ToDictionary(variable => variable.Name, StringComparer.Ordinal);

        Assert.Equal(
            new[]
            {
                PiAgentRuntimeEnvironment.AttemptToken,
                WorkspaceAgentEnvironment.InstallationToken,
                WorkspaceAgentEnvironment.TaskId,
                WorkspaceAgentEnvironment.RequirementsRevision,
                WorkspaceAgentEnvironment.RepositoryUrl,
                WorkspaceAgentEnvironment.RepositoryBranch,
                PiAgentRuntimeEnvironment.GatewayBaseUrl,
                PiAgentRuntimeEnvironment.Model,
                WorkspaceAgentEnvironment.HttpProxy,
                WorkspaceAgentEnvironment.HttpsProxy,
                WorkspaceAgentEnvironment.NoProxy,
            }.Order(StringComparer.Ordinal),
            env.Keys.Order(StringComparer.Ordinal));

        Assert.Equal("42", env[WorkspaceAgentEnvironment.TaskId].Value);
        Assert.Equal("3", env[WorkspaceAgentEnvironment.RequirementsRevision].Value);
        Assert.Equal("http://llm-gateway.llm-gateway.svc.cluster.local:8080/v1", env[PiAgentRuntimeEnvironment.GatewayBaseUrl].Value);
        Assert.Equal(Model, env[PiAgentRuntimeEnvironment.Model].Value);
        Assert.Equal("http://boundwright-egress.platform.svc.cluster.local:3128", env[WorkspaceAgentEnvironment.HttpProxy].Value);
        Assert.Equal(env[WorkspaceAgentEnvironment.HttpProxy].Value, env[WorkspaceAgentEnvironment.HttpsProxy].Value);
        Assert.Equal("localhost,127.0.0.1,llm-gateway.platform.svc.cluster.local", env[WorkspaceAgentEnvironment.NoProxy].Value);
        Assert.Null(container.EnvFrom);
    }

    [Fact]
    public void ARegisteredRuntime_AndThePlatformContract_NeverNameOneImagesVariables()
    {
        // The split's other half: a runtime's names must not leak into the platform contract, and the platform contract
        // must not carry a runtime's. Codex reads CODEX_HOME; a Copilot image will differ again, and either would start
        // and read none of Pi's variables if the Worker rendered them.
        var platform = typeof(WorkspaceAgentEnvironment)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToArray();
        var pi = typeof(PiAgentRuntimeEnvironment)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(value => value.StartsWith("PI_", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(pi);
        Assert.All(platform, name => Assert.DoesNotContain(name, pi, StringComparer.Ordinal));
    }

    [Fact]
    public void TheEntrypointIsStartedWithItsSubcommand_BecauseCommandDiscardsTheImagesCmd()
    {
        // Kubernetes `command` replaces the image's ENTRYPOINT and drops its CMD. A Job that set only the entrypoint ran it
        // bare: it logged "starting:" with nothing after it, exited 0, and the Job reported success while no agent ran
        // (#117). The documented image's CMD is ["pi"], so the argument has to travel with the command.
        var container = Assert.Single(WorkspaceObjectRenderer.AgentJob(Desired()).Spec.Template.Spec.Containers);

        Assert.Equal(["/usr/local/bin/boundwright-entrypoint"], container.Command);
        // The entrypoint's subcommand, then the runtime's own carrier for the instruction: Pi's one-shot prompt.
        Assert.Equal(["pi", "--print", "Make the change and reply."], container.Args);

        Assert.False(WorkspaceAgentOptions.SatisfiesEnabledRequirements(new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = Image,
            Model = Model,
            Arguments = [],
        }));
    }

    [Fact]
    public void APullSecretIsReferencedByName_AndOmittedEntirelyWhenUnset()
    {
        // A private agent image needs the Pod to reference a pull Secret; without one it is admitted and sits in
        // ImagePullBackOff with "failed to fetch anonymous token" (observed on the K3s install, #117). The Secret is
        // *named*, never inlined, so the rendered Job carries no credential.
        var without = WorkspaceObjectRenderer.AgentJob(Desired());
        Assert.Null(without.Spec.Template.Spec.ImagePullSecrets);

        var agent = AgentEnabled();
        agent.ImagePullSecret = "ghcr-pull";
        var with = WorkspaceObjectRenderer.AgentJob(Desired(agent));

        var reference = Assert.Single(with.Spec.Template.Spec.ImagePullSecrets);
        Assert.Equal("ghcr-pull", reference.Name);
    }

    [Fact]
    public void AnUnknownRuntimeIsRefusedAtStartup_NotRenderedWithAnotherRuntimesVariables()
    {
        // A Codex or Copilot image rendered with Pi's variables would start and read none of them: a container that looks
        // healthy and does nothing, which SPEC §19 LC-09 forbids. The catalog refuses rather than falling back to Pi.
        Assert.False(WorkspaceAgentOptions.SatisfiesEnabledRequirements(new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = Image,
            Runtime = "codex",
            Model = Model,
        }));

        Assert.Contains(PiAgentRuntimeEnvironment.Id, AgentRuntimeEnvironmentCatalog.Ids, StringComparer.Ordinal);
        Assert.Throws<InvalidOperationException>(() => AgentRuntimeEnvironmentCatalog.Get("codex"));
    }

    [Fact]
    public void TheSharedContractNamesNoRuntimesVariables()
    {
        // The split's whole point: the platform's contract must not carry one image's names, or every runtime looks like
        // Pi and a new image inherits a set of variables it never reads (the review question on #117). Pi's own names are
        // asserted where they belong — on the Pi implementation and on the rendered Job below.
        var names = typeof(WorkspaceAgentEnvironment)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToArray();

        Assert.DoesNotContain(names, name => name.StartsWith("PI_", StringComparison.Ordinal));
        Assert.DoesNotContain(names, name => name.StartsWith("CODEX_", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePiRuntimeSuppliesTheCredentialBaseUrlAndModel_AndNothingElse()
    {
        var variables = new PiAgentRuntimeEnvironment().Environment(new AgentRuntimeContext
        {
            SecretName = "attempt-secret",
            CredentialSecretKey = WorkspaceAgentEnvironment.AttemptTokenSecretKey,
            GatewayBaseUrl = "http://gateway.example/v1",
            Model = Model,
            Instruction = "Make the change and reply.",
        });

        Assert.Equal(
            new[]
            {
                PiAgentRuntimeEnvironment.AttemptToken,
                PiAgentRuntimeEnvironment.GatewayBaseUrl,
                PiAgentRuntimeEnvironment.Model,
            }.Order(StringComparer.Ordinal),
            variables.Select(variable => variable.Name).Order(StringComparer.Ordinal));

        var credential = Assert.Single(variables, variable => variable.Name == PiAgentRuntimeEnvironment.AttemptToken);
        Assert.True(credential.IsSecretBacked);
        Assert.Equal("attempt-secret", credential.SecretName);
        Assert.Null(credential.Value);
    }

    [Fact]
    public void TheModelCapabilityVariablesAppearOnlyWhenTheOperatorDeclaredThem()
    {
        // An unset window keeps the runtime's default. Writing a guessed one into the Pod would be a value nobody measured.
        var without = Assert.Single(WorkspaceObjectRenderer.AgentJob(Desired()).Spec.Template.Spec.Containers)
            .Env.Select(variable => variable.Name);
        Assert.DoesNotContain(PiAgentRuntimeEnvironment.ContextWindow, without);
        Assert.DoesNotContain(PiAgentRuntimeEnvironment.MaxOutputTokens, without);

        var agent = AgentEnabled();
        agent.ContextWindow = 262144;
        agent.MaxOutputTokens = 32768;
        var with = Assert.Single(WorkspaceObjectRenderer.AgentJob(Desired(agent)).Spec.Template.Spec.Containers)
            .Env.ToDictionary(variable => variable.Name, StringComparer.Ordinal);

        Assert.Equal("262144", with[PiAgentRuntimeEnvironment.ContextWindow].Value);
        Assert.Equal("32768", with[PiAgentRuntimeEnvironment.MaxOutputTokens].Value);
    }

    [Fact]
    public void TheTwoCredentialsAreSecretReferences_NotLiteralsAndNotTheProviderKey()
    {
        var desired = Desired();
        var job = WorkspaceObjectRenderer.AgentJob(desired);
        var container = Assert.Single(job.Spec.Template.Spec.Containers);

        var attempt = container.Env.Single(variable => variable.Name == PiAgentRuntimeEnvironment.AttemptToken);
        var installation = container.Env.Single(variable => variable.Name == WorkspaceAgentEnvironment.InstallationToken);

        Assert.Equal(desired.Agent!.SecretName, attempt.ValueFrom.SecretKeyRef.Name);
        Assert.Equal(WorkspaceAgentEnvironment.AttemptTokenSecretKey, attempt.ValueFrom.SecretKeyRef.Key);
        Assert.Equal(desired.Agent.SecretName, installation.ValueFrom.SecretKeyRef.Name);
        Assert.Equal(WorkspaceAgentEnvironment.InstallationTokenSecretKey, installation.ValueFrom.SecretKeyRef.Key);

        // The rendered Job text contains neither token. They travel only in the Secret object.
        var renderedJob = job.ToString();
        Assert.DoesNotContain(AttemptToken, renderedJob, StringComparison.Ordinal);
        Assert.DoesNotContain(InstallationToken, renderedJob, StringComparison.Ordinal);
        Assert.DoesNotContain("OPENAI_API_KEY", renderedJob, StringComparison.Ordinal);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", renderedJob, StringComparison.Ordinal);
        Assert.DoesNotContain("AppPrivateKey", renderedJob, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAgentSecretCarriesBothTokens_AndTheSupervisorCapabilityIsASeparateSecret()
    {
        var desired = Desired();
        var agentSecret = WorkspaceObjectRenderer.AgentSecret(desired);
        var capabilitySecret = WorkspaceObjectRenderer.ControlSurfaceSecret(desired);

        Assert.Equal(desired.Agent!.SecretName, agentSecret.Metadata.Name);
        Assert.Equal("1", agentSecret.Metadata.Labels["boundwright.io/lease-epoch"]);
        Assert.Equal("Opaque", agentSecret.Type);
        Assert.Equal(AttemptToken, agentSecret.StringData[WorkspaceAgentEnvironment.AttemptTokenSecretKey]);
        Assert.Equal(InstallationToken, agentSecret.StringData[WorkspaceAgentEnvironment.InstallationTokenSecretKey]);

        // The capability is for the Supervisor, not the agent: it lives in a different Secret and appears nowhere in
        // the agent Job, so mounting the Supervisor's Secret cannot expose it to the agent container. ADR-0045.
        Assert.DoesNotContain(WorkspaceAgentEnvironment.ControlSurfaceCapabilitySecretKey, agentSecret.StringData.Keys);
        Assert.Equal(desired.ControlSurfaceSecret!.Name, capabilitySecret.Metadata.Name);
        Assert.Equal("Opaque", capabilitySecret.Type);
        Assert.Equal(
            ControlCapability,
            capabilitySecret.StringData[WorkspaceAgentEnvironment.ControlSurfaceCapabilitySecretKey]);

        var job = WorkspaceObjectRenderer.AgentJob(desired);
        Assert.DoesNotContain(capabilitySecret.Metadata.Name, job.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(job.Spec.Template.Spec.Volumes ?? [], volume => volume.Secret is not null);
        Assert.DoesNotContain(
            job.Spec.Template.Spec.Containers.SelectMany(container => container.VolumeMounts ?? []),
            mount => mount.Name == capabilitySecret.Metadata.Name);

        // A rendered record or a failed assertion must not print any value either.
        Assert.DoesNotContain(AttemptToken, desired.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(InstallationToken, desired.AgentSecret!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ControlCapability, desired.ControlSurfaceSecret.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheJobHasAnActiveDeadlineFromTheRunDeadlinePlusTheFinalizationReserve()
    {
        var desired = Desired();

        // 90 minutes remain at render time; the configured reserve is five minutes, so the outer fuse is 95 minutes.
        Assert.Equal(TimeSpan.FromMinutes(95).TotalSeconds, desired.Agent!.ActiveDeadlineSeconds);
        Assert.Equal(desired.Agent.ActiveDeadlineSeconds, WorkspaceObjectRenderer.AgentJob(desired).Spec.ActiveDeadlineSeconds);
    }

    [Fact]
    public void AJobThatWouldStartPastTheRunDeadline_IsRefused()
    {
        var template = new WorkspaceTemplate(Workspace(), AgentEnabled());

        Assert.Throws<InvalidOperationException>(() => template.Render(Lease(), Now.AddMinutes(120)));
    }

    [Fact]
    public void TheProxyAndBaseUrlAreConfiguration_NotLiteralsInTheRenderer()
    {
        var moved = new WorkspaceOptions
        {
            Enabled = true,
            StorageClass = "local-path",
            EgressProxy = new WorkspaceEgressProxyOptions
            {
                Namespace = "egress-b",
                Port = 8081,
                Url = "http://egress-b.example:8081",
                NoProxy = "localhost,gateway-b.example",
            },
            Gateway = new WorkspaceGatewayOptions
            {
                Namespace = "gateway-b",
                Port = 9090,
                BaseUrl = "http://gateway-b.example:9090/v1",
            },
            Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
        };
        var desired = new WorkspaceTemplate(moved, AgentEnabled()).Render(Lease(), Now);
        var env = WorkspaceObjectRenderer.AgentJob(desired).Spec.Template.Spec.Containers.Single().Env
            .ToDictionary(variable => variable.Name, StringComparer.Ordinal);

        Assert.Equal("http://egress-b.example:8081", env[WorkspaceAgentEnvironment.HttpProxy].Value);
        Assert.Equal("http://gateway-b.example:9090/v1", env[PiAgentRuntimeEnvironment.GatewayBaseUrl].Value);
        Assert.Equal("localhost,gateway-b.example", env[WorkspaceAgentEnvironment.NoProxy].Value);
    }

    [Fact]
    public void NoRenderedJobUsesAHostPathAPrivilegedContainerOrAClusterCredential()
    {
        // The negative controls: the Job can only name the attempt's own PVC, and the Pod has no host namespace, no
        // hostPath, no privileged container, no escalation, and no ServiceAccount token (SPEC §17 SEC-02).
        var job = WorkspaceObjectRenderer.AgentJob(Desired());
        var pod = job.Spec.Template.Spec;

        Assert.False(pod.HostNetwork ?? false);
        Assert.False(pod.HostPID ?? false);
        Assert.False(pod.HostIPC ?? false);
        Assert.False(pod.AutomountServiceAccountToken);
        Assert.Null(pod.ServiceAccountName);
        Assert.Equal("Never", pod.RestartPolicy);
        Assert.All(pod.Volumes, volume => Assert.Null(volume.HostPath));

        var container = Assert.Single(pod.Containers);
        Assert.NotEqual(true, container.SecurityContext.Privileged);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.False(container.SecurityContext.ReadOnlyRootFilesystem);
    }

    [Fact]
    public void ATagOnlyImageIsRefusedAtStartup()
    {
        // SEC-08: a tag can be re-pointed, so an attempt would run something nobody pinned. The startup predicate is the
        // one the host validates with, so asserting it here is asserting the startup gate.
        Assert.False(WorkspaceAgentOptions.SatisfiesEnabledRequirements(new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = "ghcr.io/boundwright/boundwright/agent-pi:latest",
        }));
        Assert.True(WorkspaceAgentOptions.SatisfiesEnabledRequirements(AgentEnabled()));
    }

    [Theory]
    [InlineData("repo@sha256:")]
    [InlineData("repo@sha256:abc")]
    [InlineData("repo@sha256:000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("repo@sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AMalformedDigestIsNotPinned(string image)
    {
        // The old gate was `Contains("@sha256:")`, which accepted a truncated digest and an empty one — both produce an
        // image that can never resolve. The shape is exactly 64 lowercase hex characters (SEC-08).
        Assert.False(WorkspaceAgentOptions.IsDigestPinned(image));
    }

    [Fact]
    public void AnImageWithTheSwitchOffDoesNotStartAJob()
    {
        // Enabled is the switch and the only one. The template used to treat any non-empty Image as enabled, so an
        // operator's explicit off-value did nothing and a tag-only image could reach a Job through that branch.
        var desired = new WorkspaceTemplate(Workspace(), new WorkspaceAgentOptions
        {
            Enabled = false,
            Image = "ghcr.io/boundwright/boundwright/agent-pi:latest",
        }).Render(Lease(), Now);

        Assert.Null(desired.Agent);
        Assert.Null(desired.AgentSecret);
        Assert.Null(desired.ControlSurfaceSecret);
    }

    [Fact]
    public void TheLongestJobAndSecretNamesFitTheDns1123Limit()
    {
        // The epoch is capped at nine digits and Sanitize reserves that width, so even a 200-character attempt id and the
        // largest epoch produce names Kubernetes accepts. Before the cap, an epoch of seven digits overflowed.
        var id = new string('a', 200);
        var name = AttemptWorkspaceNames.AgentJob(id, long.MaxValue);
        var secret = AttemptWorkspaceNames.AgentSecret(id, long.MaxValue);
        var capability = AttemptWorkspaceNames.ControlSurfaceSecret(id, long.MaxValue);

        Assert.True(name.Length <= AttemptWorkspaceNames.MaxNameLength, $"name was {name.Length} characters");
        Assert.True(secret.Length <= AttemptWorkspaceNames.MaxNameLength, $"secret was {secret.Length} characters");
        Assert.True(capability.Length <= AttemptWorkspaceNames.MaxNameLength, $"capability Secret was {capability.Length} characters");
        Assert.EndsWith("-e999999999", name, StringComparison.Ordinal);
        Assert.EndsWith("-e999999999", secret, StringComparison.Ordinal);
        Assert.EndsWith("-e999999999", capability, StringComparison.Ordinal);
    }

    [Fact]
    public void ALimitRangeLimitAboveTheQuotaIsRefusedAtStartup()
    {
        // The Job takes its resources from the LimitRange, so a default larger than the quota is a Job admission refuses
        // after the authority probe passed. The startup predicate catches it instead.
        var options = Workspace();
        options.LimitRange.DefaultMemory = "16Gi";
        options.Quota.LimitsMemory = "8Gi";

        Assert.False(WorkspaceOptions.SatisfiesEnabledRequirements(options));
    }

    [Fact]
    public void ALimitRangeRequestAboveTheQuotaRequestIsRefusedAtStartup()
    {
        // Requests and limits are tracked separately by a quota. The first version of this check compared only the limits,
        // so a request default above `quota.requestsCpu` passed here and the Job was refused as an exceeded quota — then
        // retried forever because the refusal is not an authority denial.
        var options = Workspace();
        options.LimitRange.DefaultRequestCpu = "2";
        options.Quota.RequestsCpu = "1";

        Assert.False(WorkspaceOptions.SatisfiesEnabledRequirements(options));
    }

    [Fact]
    public void AnInvalidAgentSpecIsRefusedBeforeItReachesTheApiServer()
    {
        // A RunAsUser of 0, a relative workspace path or a negative backoff is rejected by the API server at apply, which
        // the provisioner maps to Retry forever. Failing in Validate makes it a startup-shaped failure instead.
        var options = Workspace();
        Assert.Throws<InvalidOperationException>(() => new WorkspaceTemplate(options, new WorkspaceAgentOptions
        {
            Enabled = true,
            Image = Image,
            RunAsUser = 0,
        }).Render(Lease(), Now));
    }
}
