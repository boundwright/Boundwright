using System.Text;
using Boundwright.ControlPlaneClients;
using Boundwright.Shared;
using Boundwright.Worker;
using Boundwright.Worker.ControlPlane;
using Boundwright.Worker.ControlSurface;
using Boundwright.Worker.Workspace;
using Boundwright.Worker.Workspace.Cluster;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

var options = builder.Configuration
    .GetSection(WorkerControlPlaneOptions.SectionName)
    .Get<WorkerControlPlaneOptions>()
    ?? new WorkerControlPlaneOptions();

// A token file wins over an environment variable, and wins for the same reason the Supervisor reads one: a Secret
// projected as a file is not in /proc/<pid>/environ, cannot be inherited by a child, and appears in no `docker inspect`.
// The in-cluster Worker always uses this path; a developer sets Token in appsettings.local.json instead. A path that does
// not exist throws here rather than starting with no credential. SPEC §17 SEC-06.
if (!string.IsNullOrWhiteSpace(options.TokenFile))
{
    var token = await File.ReadAllTextAsync(options.TokenFile, Encoding.UTF8);
    options.Token = token.Trim();
}

// A worker with no Control Plane and no token can only idle, which looks like health while taking
// no work. Refuse to start instead, so a misconfigured worker fails loudly. SPEC §19 LC-09.
if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.Token))
{
    throw new InvalidOperationException(
        "Worker:ControlPlane:BaseUrl and Worker:ControlPlane:Token (or TokenFile) are required; a worker that cannot reach the Control Plane must not start and pretend to take work (SPEC §19 LC-09). Set them in src/Boundwright.Worker/appsettings.local.json or mount a token file.");
}

if (options.HeartbeatInterval <= TimeSpan.Zero || options.PollInterval <= TimeSpan.Zero)
{
    throw new InvalidOperationException("Worker:ControlPlane poll and heartbeat intervals must be positive.");
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<IWorkerClient, ControlPlaneWorkerClient>();
builder.Services.AddHttpClient<ILeaseClient, ControlPlaneLeaseClient>();
builder.Services.AddHttpClient<ICommandClient, ControlPlaneCommandClient>();
builder.Services.AddHttpClient<IWorkspaceControlPlaneClient, ControlPlaneWorkspaceClient>();
builder.Services.AddHttpClient<IRunFinishClient, ControlPlaneRunFinishClient>();

// The control surface an assigned Supervisor calls. Its forwarder is deliberately a single client with the Worker's
// own credential: the Supervisor holds a tuple, never a token, and the Worker never trusts one it presents. SPEC §6.2,
// ADR-0045.
builder.Services.AddSingleton<IAssignedRunLease, AssignedRunLease>();
builder.Services.AddHttpClient<IWorkerControlPlaneForwarder, WorkerControlPlaneForwarder>();

// The workspace reconciler is the Worker's first cluster-touching behaviour: it creates the per-attempt
// namespace, PVC, quota, and network policies from a fixed template and deletes them once the run is
// finished. Disabled by default so a Worker pointed only at a Control Plane does not need a cluster; when
// enabled, startup proves the cluster authority before registering or claiming. SPEC §16.8, §19, ADR-0028.
builder.Services
    .AddOptions<WorkspaceOptions>()
    .Bind(builder.Configuration.GetSection(WorkspaceOptions.SectionName))
    .Validate<IOptions<WorkspaceAgentOptions>>(
        (workspace, agent) => WorkspaceOptions.SatisfiesEnabledRequirements(workspace, agent.Value),
        WorkspaceOptions.EnabledRequirementsMessage)
    .ValidateOnStart();
builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value);
// The agent section is validated at startup for the same reason the workspace is: a configured but tag-only image is
// refused here rather than becoming an attempt that runs something nobody pinned. SPEC §19, SEC-08.
builder.Services
    .AddOptions<WorkspaceAgentOptions>()
    .Bind(builder.Configuration.GetSection(WorkspaceAgentOptions.SectionName))
    .Validate(
        WorkspaceAgentOptions.SatisfiesEnabledRequirements,
        WorkspaceAgentOptions.EnabledRequirementsMessage)
    .ValidateOnStart();
builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<WorkspaceAgentOptions>>().Value);
builder.Services.AddSingleton(static sp => new WorkspaceTemplate(
    sp.GetRequiredService<WorkspaceOptions>(),
    sp.GetRequiredService<WorkspaceAgentOptions>()));
builder.Services.AddSingleton<IWorkspaceCluster>(static sp => new KubernetesWorkspaceCluster(
    KubernetesWorkspaceCluster.CreateClient(),
    sp.GetRequiredService<WorkspaceOptions>(),
    sp.GetRequiredService<ILogger<KubernetesWorkspaceCluster>>()));
builder.Services.AddSingleton<WorkspaceProvisioner>();
builder.Services.AddSingleton<WorkspaceCleanupService>();
builder.Services.AddSingleton<WorkspaceReconciler>();

builder.Services.AddHostedService(static sp =>
{
    // The workspace reconciler is only wired in when provisioning is enabled: a Worker with no cluster must
    // not attempt to prove authority it does not need. SPEC §19, ADR-0028.
    var workspaceOptions = sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value;
    var reconciler = workspaceOptions.Enabled ? sp.GetRequiredService<WorkspaceReconciler>() : null;

    return new WorkerLoop(
        sp.GetRequiredService<ILeaseClient>(),
        sp.GetRequiredService<ICommandClient>(),
        sp.GetRequiredService<IWorkerClient>(),
        sp.GetRequiredService<WorkerControlPlaneOptions>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<WorkerLoop>>(),
        reconciler,
        assignedRun: sp.GetRequiredService<IAssignedRunLease>(),
        finishes: sp.GetRequiredService<IRunFinishClient>());
});

var app = builder.Build();

// The Worker's namespace Service and a loopback address are the only places this listens. The chart binds Kestrel to
// loopback and the Pod IP (never 0.0.0.0) and publishes a ClusterIP Service with no node port; a local run binds
// 127.0.0.1. The attempt namespace's policy is the only ingress the chart admits. SPEC §6.2, §17 SEC-03, ADR-0045.
app.MapWorkerControlSurface();

await app.RunAsync();
return 0;

public partial class Program
{
    /// <summary>Explicit ctor so the type is a class rather than a utility bag (S1118).</summary>
    protected Program()
    {
    }
}
