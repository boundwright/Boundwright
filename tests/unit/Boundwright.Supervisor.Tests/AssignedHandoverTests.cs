using System.Net;
using System.Text;
using System.Text.Json;
using Boundwright.Worker;
using Boundwright.Worker.ControlSurface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// Runs the hand-over end to end against a fake Control Plane: the Worker claims, the assignment reaches the
/// Supervisor through the Worker's control surface, and the Supervisor reports started. The fake observes exactly one
/// client — the Worker's — and no claim from a Supervisor, which is the contract ADR-0045 makes structural.
/// SPEC §6.2, §11.3, ADR-0045.
/// </summary>
public sealed class AssignedHandoverTests
{
    [Fact]
    public async Task WorkerClaims_AssignmentReachesTheSupervisor_AndOnlyTheWorkerCallsTheControlPlane()
    {
        var controlPlane = new FakeControlPlane();
        var workerOptions = new WorkerControlPlaneOptions
        {
            BaseUrl = "http://control-plane.test",
            WorkerId = "worker-a",
            Token = "worker-secret",
            PollInterval = TimeSpan.FromSeconds(1),
            HeartbeatInterval = TimeSpan.FromSeconds(1),
        };

        var assigned = new AssignedRunLease();
        var workerLoop = new WorkerLoop(
            new ControlPlaneLeaseClient(new HttpClient(controlPlane), workerOptions, NullLogger<ControlPlaneLeaseClient>.Instance),
            new ControlPlaneCommandClient(new HttpClient(controlPlane), workerOptions, NullLogger<ControlPlaneCommandClient>.Instance),
            new ControlPlaneWorkerClient(new HttpClient(controlPlane), workerOptions, NullLogger<ControlPlaneWorkerClient>.Instance),
            workerOptions,
            TimeProvider.System,
            NullLogger<WorkerLoop>.Instance,
            assignedRun: assigned);

        await workerLoop.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => assigned.Current is not null);

            var lease = assigned.Current;
            if (lease is null)
            {
                Assert.Fail("The Worker did not record the lease it claimed.");
                return;
            }

            Assert.True(controlPlane.SawClaim, "The Worker did not claim through the Worker's own credential.");

            await using var surface = await StartWorkerSurfaceAsync(controlPlane, assigned, workerOptions);

            var capability = ControlSurfaceCapability.For(workerOptions, lease);
            var surfaceOptions = new SupervisorControlSurfaceOptions
            {
                BaseUrl = surface.Client.BaseAddress is { } address
                    ? address.ToString()
                    : throw new InvalidOperationException("The Worker surface had no address."),
                Capability = capability,
                PollInterval = TimeSpan.FromSeconds(1),
                HeartbeatInterval = TimeSpan.FromSeconds(1),
            };
            var supervisorClient = new WorkerControlSurfaceClient(new HttpClient(), surfaceOptions, NullLogger<WorkerControlSurfaceClient>.Instance);
            var runtime = new FakeAgentRuntime();
            var supervisor = new SupervisorLoop(
                new FakeLeaseClient(),
                supervisorClient,
                supervisorClient,
                supervisorClient,
                supervisorClient,
                lease,
                new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance),
                surfaceOptions,
                TimeProvider.System,
                NullLogger<SupervisorLoop>.Instance);

            await supervisor.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() =>
                    controlPlane.Count(HttpMethod.Post, "/v1/workers/worker-a/runs/1/started") == 1);
            }
            finally
            {
                await supervisor.StopAsync(CancellationToken.None);
            }

            // The Supervisor reports through the Worker. The Worker's loop claimed, every forwarded call carries the
            // Worker's credential, and nothing claimed as a Supervisor — there is no second caller and no Supervisor
            // token. The count is not asserted: a one-second poll legitimately claims again once the Supervisor's
            // report ends the run, so a count made the assertion depend on how fast the machine ran.
            Assert.True(controlPlane.SawClaim, "The Worker never claimed.");
            Assert.All(controlPlane.Requests, request => Assert.Equal("Bearer worker-secret", request.Authorization));
            Assert.False(controlPlane.SawSupervisorClaim);
        }
        finally
        {
            await workerLoop.StopAsync(CancellationToken.None);
            workerLoop.Dispose();
        }
    }

    private static async Task<TestSurface> StartWorkerSurfaceAsync(
        FakeControlPlane controlPlane,
        IAssignedRunLease assigned,
        WorkerControlPlaneOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(assigned);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IWorkerControlPlaneForwarder>(
            new WorkerControlPlaneForwarder(new HttpClient(controlPlane), options));

        var app = builder.Build();
        app.MapWorkerControlSurface();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>() is { } feature
            ? feature.Addresses.Single()
            : throw new InvalidOperationException("The Worker surface did not publish an address.");

        return new TestSurface(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private static async Task WaitUntilAsync(Func<bool> until)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!until())
        {
            if (deadline.IsCancellationRequested)
            {
                Assert.Fail("The hand-over did not reach the expected state before the test deadline.");
            }

            await Task.Delay(10, deadline.Token);
        }
    }

    private sealed class TestSurface(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, string? Authorization);

    /// <summary>
    /// The fake Control Plane. Its claim response is the only place a lease comes from; every other answer is the one a
    /// real Control Plane would give for the forwarded call. A request whose path is the lease claim with an
    /// Authorization other than the Worker's, or a Supervisor-signed claim, is recorded as such so the test can fail on
    /// it rather than only on a count.
    /// </summary>
    private sealed class FakeControlPlane : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Guards <see cref="Requests"/> and <see cref="SawClaim"/>: the Worker loop's requests and the Supervisor's arrive
        /// on their own background threads, so an unguarded List is a data race, not just an unsynchronised read.
        /// </summary>
        private readonly Lock gate = new();

        private readonly List<RecordedRequest> requests = [];
        private bool sawClaim;

        public List<RecordedRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        /// <summary>
        /// Whether a claim was answered. Once true it stays true, so the test can wait for the race it is about instead of
        /// counting: the Worker's one-second poll would otherwise claim again between two reads, and the count a test
        /// observed depended on how fast the machine ran rather than on how many times the Worker claimed.
        /// </summary>
        public bool SawClaim
        {
            get
            {
                lock (gate)
                {
                    return sawClaim;
                }
            }
        }

        public bool SawSupervisorClaim =>
            Requests.Any(request =>
                request.Path.EndsWith("/leases", StringComparison.Ordinal)
                && request.Authorization != "Bearer worker-secret");

        public int Count(HttpMethod method, string path) =>
            Requests.Count(request => request.Method == method && request.Path == path);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (gate)
            {
                requests.Add(new RecordedRequest(
                    request.Method,
                    path,
                    request.Headers.Authorization?.ToString()));
            }

            if (request.Method == HttpMethod.Put && path == "/v1/workers/worker-a")
            {
                return Answer(HttpStatusCode.OK, """{"workerId":"worker-a","state":"Ready"}""");
            }

            if (request.Method == HttpMethod.Post && path == "/v1/workers/worker-a/heartbeat")
            {
                return Answer(HttpStatusCode.OK, """{"workerId":"worker-a","state":"Ready"}""");
            }

            if (request.Method == HttpMethod.Post && path == "/v1/workers/worker-a/leases")
            {
                lock (gate)
                {
                    sawClaim = true;
                }

                return Answer(HttpStatusCode.Created, LeaseBody());
            }

            if (request.Method == HttpMethod.Post && path == "/v1/workers/worker-a/runs/1/started")
            {
                return Answer(HttpStatusCode.OK, """{"runId":1,"state":"Running"}""");
            }

            if (request.Method == HttpMethod.Get && path == "/v1/workers/worker-a/runs/1/commands")
            {
                return Answer(HttpStatusCode.OK, """{"runId":1,"nextSequence":0,"hasMore":false,"commands":[]}""");
            }

            if (request.Method == HttpMethod.Post && path == "/v1/workers/worker-a/runs/1/finished")
            {
                return Answer(HttpStatusCode.OK, """{"runId":1,"state":"Finished"}""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                return Answer(HttpStatusCode.NoContent, string.Empty);
            }

            return Answer(HttpStatusCode.NotFound, """{"title":"not found"}""");
        }

        private static string LeaseBody() =>
            JsonSerializer.Serialize(
                new
                {
                    leaseId = 9,
                    runId = 1,
                    leaseEpoch = 3,
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    attemptToken = "attempt-token",
                    attemptId = "attempt-1",
                    taskId = 1,
                    requirementsRevision = 1,
                    repositoryUrl = "https://github.com/boundwright/example.git",
                    branch = "issue-123-assigned",
                    instruction = "Implement the slice.",
                    steerKey = "steer-key",
                    deadline = DateTimeOffset.UtcNow.AddHours(1),
                },
                Json);

        private static HttpResponseMessage Answer(HttpStatusCode statusCode, string body) =>
            new(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
