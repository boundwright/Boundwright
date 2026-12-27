using Boundwright.Contracts.Runtime;
using Boundwright.ControlPlaneClients;
using Boundwright.Shared;
using Boundwright.Supervisor;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

// An assigned Supervisor has no Control Plane credential and no claim: the Worker holds the lease, and a run it was
// not handed is not a run it may start. Both sections are validated before the host is built, so a missing assignment
// or capability is a startup refusal rather than a process that idles or, worse, claims. SPEC §6.2, §19 LC-09,
// ADR-0045.
var assignment = SupervisorAssignmentOptions.Bind(builder.Configuration);
var surface = SupervisorControlSurfaceOptions.Bind(builder.Configuration);

builder.Services.AddSingleton(assignment);
builder.Services.AddSingleton(surface);
builder.Services.AddSingleton(assignment.ToLease());
builder.Services.AddSingleton(TimeProvider.System);

// The shared client interfaces are bound to the Worker control surface. Their signatures are unchanged, so the loop's
// decisions are unchanged; only the transport beneath them moves from the Control Plane to the Worker. The Supervisor
// sends the lease tuple and the per-run capability, and never an Authorization header. SPEC §6.2, ADR-0045.
builder.Services.AddHttpClient<IWorkerClient, WorkerControlSurfaceClient>();
builder.Services.AddHttpClient<ILeaseClient, WorkerControlSurfaceClient>();
builder.Services.AddHttpClient<ICommandClient, WorkerControlSurfaceClient>();
builder.Services.AddHttpClient<IRunStartClient, WorkerControlSurfaceClient>();
builder.Services.AddHttpClient<IRunFinishClient, WorkerControlSurfaceClient>();

// The adapter is config-selected and never silently replaced. The fake remains the default for local development and
// contract tests; a real adapter is selected by its registered name. The catalog is the only composition point, so
// adding an engine does not add another branch here. An unknown value has already been refused by
// SupervisorRuntimeOptions.Bind. SPEC §16.7.
var runtimeOptions = SupervisorRuntimeOptions.Bind(builder.Configuration);
builder.Services.AddSingleton(runtimeOptions);
SupervisorRuntimeAdapterCatalog.Register(builder.Services, runtimeOptions.Adapter);
builder.Services.AddSingleton<IAgentRunHost, AgentSupervisor>();

builder.Services.AddHostedService(static sp => new SupervisorLoop(
    sp.GetRequiredService<ILeaseClient>(),
    sp.GetRequiredService<IRunStartClient>(),
    sp.GetRequiredService<IRunFinishClient>(),
    sp.GetRequiredService<ICommandClient>(),
    sp.GetRequiredService<IWorkerClient>(),
    sp.GetRequiredService<WorkerLease>(),
    sp.GetRequiredService<IAgentRunHost>(),
    sp.GetRequiredService<SupervisorControlSurfaceOptions>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<SupervisorLoop>>()));

var host = builder.Build();
await host.RunAsync();
