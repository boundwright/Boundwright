using System.Globalization;
using System.Net;
using System.Text.Json;
using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlaneClients;
using Microsoft.Extensions.Logging;

namespace Boundwright.Supervisor;

/// <summary>
/// The assigned Supervisor's client for the Worker control surface. Every call presents the lease tuple and the
/// per-run capability, and the Worker makes the Control Plane call under its own credential. The Supervisor therefore
/// never claims, never registers itself, and never talks to the Control Plane. SPEC §6.2, §11.3, ADR-0045.
/// </summary>
/// <remarks>
/// The route names are the Worker's <c>/v1/assigned-runs</c> aliases, so no worker id is needed and the Worker's own
/// identity is the only one the Control Plane sees. The interface signatures are the shared ones, so the loop's
/// decisions are unchanged; only the transport beneath them moves. A <c>409</c> is still a fence decision and a
/// <c>502</c> is still an unavailable Control Plane, because the Worker forwards the Control Plane's answer unchanged.
/// </remarks>
public sealed class WorkerControlSurfaceClient(
    HttpClient http,
    SupervisorControlSurfaceOptions options,
    ILogger<WorkerControlSurfaceClient> logger)
    : ILeaseClient, IRunStartClient, IRunFinishClient, ICommandClient, IWorkerClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Uri _baseUrl = ResolveBaseUrl(options.BaseUrl);
    private readonly string _capability = ResolveCapability(options.Capability);

    /// <summary>
    /// An assigned Supervisor has nothing to claim: the Worker holds the lease. This is an explicit refusal rather
    /// than a silent empty answer, so a caller that reintroduces a claim path fails instead of idling.
    /// </summary>
    public Task<LeaseAcquisition> ClaimAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "An assigned Supervisor does not claim; the Worker holds the lease (ADR-0045).");

    /// <summary>
    /// The Worker renews the lease it holds, so the Supervisor's view cannot outlive it by asking again. Reporting
    /// the assignment's own expiry keeps the loop's shape without inventing a second lease owner.
    /// </summary>
    public Task<(LeaseCallOutcome Outcome, DateTimeOffset? ExpiresAt)> HeartbeatAsync(
        WorkerLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return Task.FromResult<(LeaseCallOutcome, DateTimeOffset?)>((LeaseCallOutcome.Accepted, lease.ExpiresAt));
    }

    /// <summary>
    /// The Worker owns the release, so the Supervisor has nothing to give up. It never calls the Control Plane.
    /// </summary>
    public Task<bool> ReleaseAsync(WorkerLease lease, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    public async Task<RunStartOutcome> ReportRunningAsync(WorkerLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);

        using var request = CreateRequest(
            HttpMethod.Post,
            $"v1/assigned-runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/started",
            lease);
        request.Content = JsonContent.Create(new { leaseId = lease.LeaseId, leaseEpoch = lease.LeaseEpoch });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return RunStartOutcome.Accepted;
            }

            if (IsFence(response.StatusCode))
            {
                logger.LogWarning(
                    "Run start report for run {RunId} was refused by the Worker's fence; this Supervisor no longer holds the assignment.",
                    lease.RunId);
                return RunStartOutcome.Fenced;
            }

            logger.LogWarning("Run start report answered {StatusCode}.", (int)response.StatusCode);
            return RunStartOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Worker control surface unreachable while reporting run {RunId} started.", lease.RunId);
            return RunStartOutcome.Unavailable;
        }
    }

    public async Task<RunFinishOutcome> ReportFinishedAsync(
        WorkerLease lease,
        AgentRunOutcome outcome,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);

        using var request = CreateRequest(
            HttpMethod.Post,
            $"v1/assigned-runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/finished",
            lease);
        request.Content = JsonContent.Create(new
        {
            leaseId = lease.LeaseId,
            leaseEpoch = lease.LeaseEpoch,
            outcome = outcome.ToString(),
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return RunFinishOutcome.Accepted;
            }

            if (IsFence(response.StatusCode))
            {
                logger.LogWarning(
                    "Run finish report for run {RunId} was refused by the Worker's fence; this Supervisor no longer holds the assignment.",
                    lease.RunId);
                return RunFinishOutcome.Fenced;
            }

            logger.LogWarning("Run finish report answered {StatusCode}.", (int)response.StatusCode);
            return RunFinishOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Worker control surface unreachable while reporting run {RunId} finished.", lease.RunId);
            return RunFinishOutcome.Unavailable;
        }
    }

    public async Task<CommandPullOutcome> PullAsync(
        WorkerLease lease,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var path = $"v1/assigned-runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/commands"
            + $"?leaseId={lease.LeaseId.ToString(CultureInfo.InvariantCulture)}"
            + $"&leaseEpoch={lease.LeaseEpoch.ToString(CultureInfo.InvariantCulture)}"
            + $"&afterSequence={afterSequence.ToString(CultureInfo.InvariantCulture)}";

        using var request = CreateRequest(HttpMethod.Get, path, lease);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (IsFence(response.StatusCode))
            {
                logger.LogWarning(
                    "Command pull for run {RunId} was refused by the Worker's fence; this Supervisor no longer holds the assignment.",
                    lease.RunId);
                return new CommandPullOutcome.Fenced();
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Command pull answered {StatusCode}.", (int)response.StatusCode);
                return new CommandPullOutcome.Unavailable();
            }

            var body = await response.Content.ReadFromJsonAsync<BatchBody>(Json, cancellationToken);
            return body is null
                ? new CommandPullOutcome.Unavailable()
                : new CommandPullOutcome.Pulled(new CommandBatch(
                    [.. body.Commands.Select(c => new WorkerCommand(
                        c.CommandId,
                        c.RunId,
                        c.Sequence,
                        c.Type,
                        c.Attempt,
                        c.FinalizationToken,
                        c.CredentialExpiresAt,
                        c.Mode,
                        c.Message,
                        c.GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                        c.Actions ?? []))],
                    body.NextSequence,
                    body.HasMore));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Worker control surface unreachable while pulling commands for run {RunId}.", lease.RunId);
            return new CommandPullOutcome.Unavailable();
        }
    }

    public async Task<CommandAcknowledgementOutcome> AcknowledgeAsync(
        WorkerLease lease,
        long commandId,
        CommandReport report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var path = $"v1/assigned-runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/commands"
            + $"/{commandId.ToString(CultureInfo.InvariantCulture)}/acknowledgement";

        using var request = CreateRequest(HttpMethod.Post, path, lease);
        request.Content = JsonContent.Create(new
        {
            leaseId = lease.LeaseId,
            leaseEpoch = lease.LeaseEpoch,
            status = report.Status.ToString(),
            result = report.Result,
            errorCode = report.ErrorCode,
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return CommandAcknowledgementOutcome.Accepted;
            }

            if (IsFence(response.StatusCode))
            {
                logger.LogWarning(
                    "Acknowledging command {CommandId} on run {RunId} was refused by the Worker's fence.",
                    commandId,
                    lease.RunId);
                return CommandAcknowledgementOutcome.Fenced;
            }

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                return CommandAcknowledgementOutcome.Refused;
            }

            logger.LogWarning(
                "Acknowledging command {CommandId} answered {StatusCode}.",
                commandId,
                (int)response.StatusCode);
            return CommandAcknowledgementOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Worker control surface unreachable while acknowledging command {CommandId}.", commandId);
            return CommandAcknowledgementOutcome.Unavailable;
        }
    }

    /// <summary>
    /// An assigned Supervisor has no registration of its own: the Worker owns the row and the heartbeat. This is an
    /// explicit refusal rather than a forwarding call under the wrong name. SPEC §19, ADR-0025, ADR-0045.
    /// </summary>
    public Task<RegistrationResult> RegisterAsync(WorkerState state, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "An assigned Supervisor does not register; the Worker owns the registration (ADR-0045).");

    public async Task<WorkerState?> HeartbeatAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, "v1/assigned-runs/heartbeat");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Worker heartbeat answered {StatusCode}.", (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadFromJsonAsync<WorkerBody>(Json, cancellationToken);
            return ParseState(body?.State);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Worker control surface unreachable while heartbeating the registration.");
            return null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            logger.LogWarning(ex, "Worker heartbeat body was not a shape this Supervisor understands.");
            return null;
        }
    }

    /// <summary>
    /// The Worker owns the registration, so the Supervisor has nothing to remove. It is not this process's row.
    /// </summary>
    public Task<bool> DeregisterAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, WorkerLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return CreateRequest(method, path);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        // The tuple travels in the path/body, not as a credential, and no Authorization header is sent: the Worker
        // makes the Control Plane call with the only credential that exists (SPEC §6.2, ADR-0045).
        var request = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        request.Headers.TryAddWithoutValidation(ControlSurfaceCapability.HeaderName, _capability);
        return request;
    }

    private static bool IsFence(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Conflict
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden;

    private static WorkerState? ParseState(string? state) => state switch
    {
        nameof(WorkerState.Ready) => WorkerState.Ready,
        nameof(WorkerState.Draining) => WorkerState.Draining,
        nameof(WorkerState.Unready) => WorkerState.Unready,
        _ => null,
    };

    private static Uri ResolveBaseUrl(string? baseUrl) =>
        baseUrl is { } value
            && Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && parsed.Scheme is "http" or "https"
            ? parsed
            : throw new InvalidOperationException(
                $"{SupervisorControlSurfaceOptions.SectionName}:BaseUrl must be an absolute URL; the Supervisor cannot guess where the Worker control surface lives (SPEC §6.2, ADR-0045).");

    private static string ResolveCapability(string? capability) =>
        string.IsNullOrWhiteSpace(capability)
            ? throw new InvalidOperationException(
                $"{SupervisorControlSurfaceOptions.SectionName}:Capability is required; the Worker refuses a call that presents none (SPEC §11.3, ADR-0045).")
            : capability;

    private sealed record WorkerBody(string State);

    private sealed record BatchBody(long NextSequence, bool HasMore, IReadOnlyList<CommandBody> Commands);

    private sealed record CommandBody(
        long CommandId,
        long RunId,
        long Sequence,
        AgentCommandType Type,
        int Attempt,
        string? FinalizationToken,
        DateTimeOffset? CredentialExpiresAt,
        DeliveryMode Mode,
        string? Message,
        long? GracePeriodSeconds,
        IReadOnlyList<FinalizationAction>? Actions);
}
