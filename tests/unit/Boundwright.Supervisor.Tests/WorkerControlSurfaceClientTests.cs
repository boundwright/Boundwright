using System.Net;
using System.Text;
using Boundwright.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// The assigned Supervisor's four run calls reach the Worker control surface with the lease tuple and the per-run
/// capability, never a Control Plane credential. The Worker supplies the only credential the fake Control Plane sees,
/// so these assertions are the boundary SPEC §6.2 and ADR-0045 describe. It also proves the claim path is not merely
/// disabled: this client refuses it.
/// </summary>
public sealed class WorkerControlSurfaceClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkerLease Lease() =>
        new(9, 41, 3, Now.AddMinutes(5), AttemptId: "attempt-41", TaskId: 7);

    private static WorkerControlSurfaceClient Client(RecordingHandler handler) =>
        new(
            new HttpClient(handler),
            new SupervisorControlSurfaceOptions
            {
                BaseUrl = "http://worker.test",
                Capability = "capability-for-this-assignment",
            },
            NullLogger<WorkerControlSurfaceClient>.Instance);

    [Fact]
    public void Claim_IsRefusedExplicitly_NotAnsweredWithAnEmptyLease()
    {
        var client = Client(new RecordingHandler());

        var exception = Assert.Throws<NotSupportedException>(() => { _ = client.ClaimAsync(CancellationToken.None); });

        Assert.Contains("does not claim", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLeaseHeartbeatAndRelease_AreLocal_NoCallLeavesTheSupervisor()
    {
        var handler = new RecordingHandler();
        var client = Client(handler);

        var (outcome, expiresAt) = await client.HeartbeatAsync(Lease(), CancellationToken.None);
        var released = await client.ReleaseAsync(Lease(), CancellationToken.None);

        // The Worker renews and releases the lease it holds. A Supervisor that also renewed would be a second lease
        // owner, and the release would give away a lease it never held. SPEC §11.3, ADR-0045.
        Assert.Equal(LeaseCallOutcome.Accepted, outcome);
        Assert.Equal(Lease().ExpiresAt, expiresAt);
        Assert.True(released);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AStartReport_CarriesTheTupleAndCapability_WithoutAnAuthorizationHeader()
    {
        var handler = new RecordingHandler { Body = """{"runId":41,"state":"Running"}""" };
        var client = Client(handler);

        var outcome = await client.ReportRunningAsync(Lease(), CancellationToken.None);

        Assert.Equal(RunStartOutcome.Accepted, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/assigned-runs/41/started", request.Path);
        Assert.Null(request.Authorization);
        Assert.Equal("capability-for-this-assignment", request.Capability);
        Assert.Equal("""{"leaseId":9,"leaseEpoch":3}""", request.Body);
    }

    [Fact]
    public async Task AFinishReport_CarriesTheTupleOutcomeAndCapability()
    {
        var handler = new RecordingHandler();
        var client = Client(handler);

        var outcome = await client.ReportFinishedAsync(Lease(), AgentRunOutcome.Completed, CancellationToken.None);

        Assert.Equal(RunFinishOutcome.Accepted, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v1/assigned-runs/41/finished", request.Path);
        Assert.Null(request.Authorization);
        Assert.Equal("capability-for-this-assignment", request.Capability);
        Assert.Contains("\"leaseId\":9", request.Body, StringComparison.Ordinal);
        Assert.Contains("\"leaseEpoch\":3", request.Body, StringComparison.Ordinal);
        Assert.Contains("\"outcome\":\"Completed\"", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandPull_CarriesTheTupleAndCursor()
    {
        var handler = new RecordingHandler
        {
            Body = """{"runId":41,"nextSequence":4,"hasMore":false,"commands":[]}""",
        };
        var client = Client(handler);

        var outcome = await client.PullAsync(Lease(), 2, CancellationToken.None);

        var pulled = Assert.IsType<CommandPullOutcome.Pulled>(outcome);
        Assert.Empty(pulled.Batch.Commands);
        Assert.Equal(4, pulled.Batch.NextSequence);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/v1/assigned-runs/41/commands", request.Path);
        Assert.Equal("?leaseId=9&leaseEpoch=3&afterSequence=2", request.Query);
        Assert.Null(request.Authorization);
        Assert.Equal("capability-for-this-assignment", request.Capability);
    }

    [Fact]
    public async Task AnAcknowledgement_CarriesTheReportAndCapability()
    {
        var handler = new RecordingHandler();
        var client = Client(handler);

        var outcome = await client.AcknowledgeAsync(
            Lease(),
            7,
            CommandReport.Applied("done"),
            CancellationToken.None);

        Assert.Equal(CommandAcknowledgementOutcome.Accepted, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v1/assigned-runs/41/commands/7/acknowledgement", request.Path);
        Assert.Null(request.Authorization);
        Assert.Equal("capability-for-this-assignment", request.Capability);
        Assert.Contains("\"status\":\"Applied\"", request.Body, StringComparison.Ordinal);
        Assert.Contains("\"result\":\"done\"", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARegistrationHeartbeat_AsksTheWorker_AndReportsTheAssignedState()
    {
        var handler = new RecordingHandler { Body = """{"workerId":"worker-a","state":"Ready"}""" };
        var client = Client(handler);

        var state = await client.HeartbeatAsync(CancellationToken.None);

        Assert.Equal(WorkerState.Ready, state);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v1/assigned-runs/heartbeat", request.Path);
        Assert.Null(request.Authorization);
        Assert.Equal("capability-for-this-assignment", request.Capability);
    }

    [Fact]
    public void Register_IsRefusedExplicitly_NotForwardedUnderTheWrongName()
    {
        var client = Client(new RecordingHandler());

        var exception = Assert.Throws<NotSupportedException>(() => { _ = client.RegisterAsync(WorkerState.Ready, CancellationToken.None); });

        Assert.Contains("does not register", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFence_IsMappedToTheSharedOutcome_NotToUnavailable()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.Conflict, Body = """{"reason":"LeaseRefused"}""" };
        var client = Client(handler);

        Assert.Equal(RunStartOutcome.Fenced, await client.ReportRunningAsync(Lease(), CancellationToken.None));
        Assert.IsType<CommandPullOutcome.Fenced>(await client.PullAsync(Lease(), 0, CancellationToken.None));
        Assert.Equal(
            CommandAcknowledgementOutcome.Fenced,
            await client.AcknowledgeAsync(Lease(), 1, CommandReport.Applied(), CancellationToken.None));
    }

    [Fact]
    public async Task ARefusedCapability_IsAFence_NotAnEndlessRetry()
    {
        var handler = new RecordingHandler { StatusCode = HttpStatusCode.Unauthorized };
        var client = Client(handler);

        Assert.Equal(RunStartOutcome.Fenced, await client.ReportRunningAsync(Lease(), CancellationToken.None));
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string Query,
        string? Authorization,
        string? Capability,
        string? Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        public HttpStatusCode StatusCode { get; init; } = HttpStatusCode.OK;

        public string Body { get; init; } = """{"status":"ok"}""";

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
                request.Headers.TryGetValues(ControlSurfaceCapability.HeaderName, out var values)
                    ? values.FirstOrDefault()
                    : null,
                body));

            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
