using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Worker.ControlSurface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Boundwright.Worker.Tests;

/// <summary>
/// Drives the control surface over real HTTP with a fake Control Plane. The request carries the tuple and the assignment's
/// capability, never a Control Plane credential; the Worker supplies the one credential the fake sees, and a stale epoch
/// returns a fence before the fake records a call. SPEC §6.2, §11.3, ADR-0045.
/// </summary>
public sealed class WorkerControlSurfaceTests
{
    private const string WorkerToken = "worker-secret";
    private const string AttemptedSupervisorToken = "supervisor-must-not-be-trusted";
    private const string Capability = "surface-capability-for-this-lease";

    private static WorkerLease Lease(long runId = 1, long leaseId = 10, long epoch = 3) =>
        new(leaseId, runId, epoch, DateTimeOffset.UtcNow.AddMinutes(5));

    private static AssignedRunLease Assigned() => Assigned(Lease());

    private static AssignedRunLease Assigned(WorkerLease lease)
    {
        var assigned = new AssignedRunLease();
        assigned.Assign(lease, Capability);
        return assigned;
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation(ControlSurfaceCapability.HeaderName, Capability);
        return request;
    }

    [Fact]
    public async Task AStartedReport_IsForwardedWithTheTupleAndOnlyTheWorkersCredential()
    {
        var controlPlane = new RecordingHandler
        {
            Body = """{"runId":1,"state":"Running"}""",
        };
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var request = Authorized(
            HttpMethod.Post,
            "/v1/workers/supervisor-a/runs/1/started",
            JsonContent("""{"leaseId":10,"leaseEpoch":3}"""));
        // A Supervisor has no such credential to present. If it sends one anyway, the Worker must ignore it rather
        // than forwarding it or trusting it.
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {AttemptedSupervisorToken}");

        using var response = await surface.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"runId":1,"state":"Running"}""", await response.Content.ReadAsStringAsync());

        // Exactly one client and one identity: the Worker's. The path's supervisor-a is not authoritative.
        var forwarded = Assert.Single(controlPlane.Requests);
        Assert.Equal(HttpMethod.Post, forwarded.Method);
        Assert.Equal("/v1/workers/worker-a/runs/1/started", forwarded.Path);
        Assert.Equal($"Bearer {WorkerToken}", forwarded.Authorization);
        Assert.NotEqual($"Bearer {AttemptedSupervisorToken}", forwarded.Authorization);
        Assert.Equal("""{"leaseId":10,"leaseEpoch":3}""", forwarded.Body);
    }

    [Fact]
    public async Task ARequestWithoutAnAuthorizationHeader_UsesTheRunCapability()
    {
        var controlPlane = new RecordingHandler();
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Post,
                "/v1/assigned-runs/1/started",
                JsonContent("""{"leaseId":10,"leaseEpoch":3}""")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(controlPlane.Requests);
        Assert.Equal("""{"leaseId":10,"leaseEpoch":3}""", forwarded.Body);
        Assert.Equal($"Bearer {WorkerToken}", forwarded.Authorization);
    }

    [Fact]
    public async Task AFencedControlPlaneAnswer_IsReturnedVerbatim()
    {
        const string problem = """{"title":"Lease refused","reason":"LeaseRefused","fence":"StaleEpoch"}""";
        var controlPlane = new RecordingHandler
        {
            StatusCode = HttpStatusCode.Conflict,
            Body = problem,
            ContentType = "application/problem+json",
        };
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Post,
                "/v1/assigned-runs/1/started",
                JsonContent("""{"leaseId":10,"leaseEpoch":3}""")));

        // The Worker does not translate a decision: the Supervisor's existing 409 mapping keeps working. SPEC §11.3.
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(problem, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AStaleEpoch_IsRefusedBeforeTheControlPlaneIsCalled()
    {
        var controlPlane = new RecordingHandler();
        await using var surface = await StartAsync(controlPlane, Assigned(Lease(epoch: 3)));

        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Post,
                "/v1/workers/supervisor-a/runs/1/started",
                JsonContent("""{"leaseId":10,"leaseEpoch":2}""")));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("LeaseRefused", body["reason"]!.GetValue<string>());
        Assert.Equal("StaleEpoch", body["fence"]!.GetValue<string>());
        Assert.Contains("epoch", body["detail"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        // Zero calls left the cluster: the refusal is a fence decision, not a forwarded 409. SPEC §11.3, ADR-0045.
        Assert.Empty(controlPlane.Requests);
    }

    [Fact]
    public async Task ACommandPull_ForwardsTheTupleAndCursor_AndReturnsTheBatchVerbatim()
    {
        const string batch = """{"runId":1,"nextSequence":4,"hasMore":false,"commands":[]}""";
        var controlPlane = new RecordingHandler { Body = batch };
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Get,
                "/v1/workers/supervisor-a/runs/1/commands?leaseId=10&leaseEpoch=3&afterSequence=2&max=5"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(batch, await response.Content.ReadAsStringAsync());

        var forwarded = Assert.Single(controlPlane.Requests);
        Assert.Equal(HttpMethod.Get, forwarded.Method);
        Assert.Equal("/v1/workers/worker-a/runs/1/commands", forwarded.Path);
        Assert.Equal("?leaseId=10&leaseEpoch=3&afterSequence=2&max=5", forwarded.Query);
        Assert.Equal($"Bearer {WorkerToken}", forwarded.Authorization);
    }

    [Fact]
    public async Task AnAcknowledgement_ForwardsTheBodyAndReturnsTheControlPlanesAnswer()
    {
        const string answer = """{"commandId":7,"status":"Applied"}""";
        var controlPlane = new RecordingHandler { Body = answer };
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        const string acknowledgement =
            """{"leaseId":10,"leaseEpoch":3,"status":"Applied","result":"done","errorCode":null}""";
        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Post,
                "/v1/assigned-runs/1/commands/7/acknowledgement",
                JsonContent(acknowledgement)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(answer, await response.Content.ReadAsStringAsync());

        var forwarded = Assert.Single(controlPlane.Requests);
        Assert.Equal("/v1/workers/worker-a/runs/1/commands/7/acknowledgement", forwarded.Path);
        Assert.Equal(acknowledgement, forwarded.Body);
        Assert.Equal($"Bearer {WorkerToken}", forwarded.Authorization);
    }

    [Fact]
    public async Task TheRegistrationHeartbeat_IsForwardedWithTheWorkersIdentity_AndNoCallerCredential()
    {
        const string state = """{"workerId":"worker-a","state":"Ready"}""";
        var controlPlane = new RecordingHandler { Body = state };
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var request = Authorized(HttpMethod.Post, "/v1/workers/supervisor-a/heartbeat");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {AttemptedSupervisorToken}");
        using var response = await surface.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(state, await response.Content.ReadAsStringAsync());

        var forwarded = Assert.Single(controlPlane.Requests);
        Assert.Equal("/v1/workers/worker-a/heartbeat", forwarded.Path);
        Assert.Equal($"Bearer {WorkerToken}", forwarded.Authorization);
    }

    [Fact]
    public async Task ARequestWithoutTheAssignmentsCapability_IsRefusedBeforeTheControlPlaneIsCalled()
    {
        var controlPlane = new RecordingHandler();
        await using var surface = await StartAsync(controlPlane, Assigned());

        using var response = await surface.Client.PostAsync(
            "/v1/assigned-runs/1/started",
            JsonContent("""{"leaseId":10,"leaseEpoch":3}"""));

        // The tuple is identity, not proof. Every attempt namespace can reach the Service, so a caller that does not hold
        // the capability cannot spend the Worker's Control Plane credential. SPEC §6.2, §11.3, ADR-0045.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("ControlCapabilityRefused", body["reason"]!.GetValue<string>());
        Assert.Empty(controlPlane.Requests);
    }

    [Fact]
    public async Task ARequestWithAnotherAssignmentsCapability_IsRefused()
    {
        var controlPlane = new RecordingHandler();
        await using var surface = await StartAsync(controlPlane, Assigned());

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/assigned-runs/1/started")
        {
            Content = JsonContent("""{"leaseId":10,"leaseEpoch":3}"""),
        };
        request.Headers.TryAddWithoutValidation(ControlSurfaceCapability.HeaderName, "another-runs-capability");

        using var response = await surface.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(controlPlane.Requests);
    }

    [Fact]
    public async Task ARequestBodyWithoutTheTuple_Is400_AndTheControlPlaneIsNotCalled()
    {
        var controlPlane = new RecordingHandler();
        var assigned = Assigned();
        await using var surface = await StartAsync(controlPlane, assigned);

        using var response = await surface.Client.SendAsync(
            Authorized(
                HttpMethod.Post,
                "/v1/assigned-runs/1/started",
                JsonContent("""{"leaseId":10}""")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(controlPlane.Requests);
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static async Task<TestSurface> StartAsync(
        RecordingHandler handler,
        IAssignedRunLease assigned)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(assigned);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IWorkerControlPlaneForwarder>(new WorkerControlPlaneForwarder(
            new HttpClient(handler),
            new WorkerControlPlaneOptions
            {
                BaseUrl = "http://control-plane.test",
                WorkerId = "worker-a",
                Token = WorkerToken,
            }));

        var app = builder.Build();
        app.MapWorkerControlSurface();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        return new TestSurface(app, new HttpClient { BaseAddress = new Uri(address) });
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

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string Query,
        string? Authorization,
        string? Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        public HttpStatusCode StatusCode { get; init; } = HttpStatusCode.OK;

        public string Body { get; init; } = """{"status":"ok"}""";

        public string ContentType { get; init; } = "application/json";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.AbsolutePath,
                request.RequestUri.Query,
                request.Headers.Authorization?.ToString(),
                body));

            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(Body, Encoding.UTF8, ContentType),
            };
        }
    }
}
