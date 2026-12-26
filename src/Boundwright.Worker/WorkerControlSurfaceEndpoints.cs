using System.Globalization;
using System.Text;
using System.Text.Json;
using Boundwright.Contracts.Lifecycle;
using Microsoft.AspNetCore.Http;

namespace Boundwright.Worker;

/// <summary>
/// The in-cluster control surface an assigned Supervisor calls instead of holding a Control Plane credential. Each
/// run-scoped call must present the <c>(runId, leaseId, leaseEpoch)</c> tuple; the Worker checks it against the lease
/// it holds, then forwards the call with its own credential. A tuple the Worker does not hold is refused with a
/// <c>409</c> that names the fence before any request leaves the cluster. SPEC §6.2, §11.3, ADR-0045.
/// </summary>
/// <remarks>
/// The route shape mirrors the Control Plane's worker routes so the Supervisor's existing clients can bind their base
/// address to the Worker. The semantic <c>/v1/assigned-runs</c> aliases name the same operations without a worker id;
/// the worker id in the mirrored path is deliberately not authoritative. Nothing here reads a caller's
/// <c>Authorization</c> header, so a Supervisor that presents one is ignored rather than trusted.
/// </remarks>
public static class WorkerControlSurfaceEndpoints
{
    public static IEndpointRouteBuilder MapWorkerControlSurface(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Mirrored Control Plane shapes: the four calls the Supervisor's clients already make. The worker id is part
        // of the path so an existing client can bind its base address unchanged, but it is deliberately not bound to a
        // handler argument: the Worker's own id is the only authority, and a caller must not be able to select one.
#pragma warning disable ASP0018
        endpoints.MapPost("/v1/workers/{workerId}/runs/{runId:long}/started", ReportStartedAsync);
        endpoints.MapPost("/v1/workers/{workerId}/runs/{runId:long}/finished", ReportFinishedAsync);
        endpoints.MapGet("/v1/workers/{workerId}/runs/{runId:long}/commands", PullCommandsAsync);
        endpoints.MapPost(
            "/v1/workers/{workerId}/runs/{runId:long}/commands/{commandId:long}/acknowledgement",
            AcknowledgeCommandAsync);
        endpoints.MapPost("/v1/workers/{workerId}/heartbeat", HeartbeatAsync);
#pragma warning restore ASP0018

        // The same surface named for what it is: one assigned run, no worker id in the path.
        endpoints.MapPost("/v1/assigned-runs/{runId:long}/started", ReportStartedAsync);
        endpoints.MapPost("/v1/assigned-runs/{runId:long}/finished", ReportFinishedAsync);
        endpoints.MapGet("/v1/assigned-runs/{runId:long}/commands", PullCommandsAsync);
        endpoints.MapPost(
            "/v1/assigned-runs/{runId:long}/commands/{commandId:long}/acknowledgement",
            AcknowledgeCommandAsync);
        endpoints.MapPost("/v1/assigned-runs/heartbeat", HeartbeatAsync);

        return endpoints;
    }

    private static async Task<IResult> ReportStartedAsync(
        long runId,
        HttpRequest request,
        IAssignedRunLease assigned,
        IWorkerControlPlaneForwarder forwarder,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (ReadFence(body) is not { } fence)
        {
            return InvalidFenceBody();
        }

        if (Refuse(runId, fence.LeaseId, fence.LeaseEpoch, assigned, timeProvider) is { } refusal)
        {
            return refusal;
        }

        return await ForwardAsync(
            token => forwarder.ReportStartedAsync(runId, body, token),
            cancellationToken);
    }

    private static async Task<IResult> ReportFinishedAsync(
        long runId,
        HttpRequest request,
        IAssignedRunLease assigned,
        IWorkerControlPlaneForwarder forwarder,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (ReadFence(body) is not { } fence)
        {
            return InvalidFenceBody();
        }

        if (Refuse(runId, fence.LeaseId, fence.LeaseEpoch, assigned, timeProvider) is { } refusal)
        {
            return refusal;
        }

        return await ForwardAsync(
            token => forwarder.ReportFinishedAsync(runId, body, token),
            cancellationToken);
    }

    private static async Task<IResult> PullCommandsAsync(
        long runId,
        HttpRequest request,
        IAssignedRunLease assigned,
        IWorkerControlPlaneForwarder forwarder,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryReadPositive(request.Query["leaseId"], out var leaseId)
            || !TryReadLong(request.Query["leaseEpoch"], out var leaseEpoch)
            || !TryReadLong(request.Query["afterSequence"], out var afterSequence))
        {
            return Invalid(
                "A pull must present the numeric 'leaseId', 'leaseEpoch', and 'afterSequence' it holds.");
        }

        int? max = null;
        if (request.Query.TryGetValue("max", out var rawMax))
        {
            if (!TryReadLong(rawMax, out var parsedMax) || parsedMax is <= 0 or > int.MaxValue)
            {
                return Invalid("'max' must be a positive integer when supplied.");
            }

            max = (int)parsedMax;
        }

        if (Refuse(runId, leaseId, leaseEpoch, assigned, timeProvider) is { } refusal)
        {
            return refusal;
        }

        return await ForwardAsync(
            token => forwarder.PullCommandsAsync(runId, leaseId, leaseEpoch, afterSequence, max, token),
            cancellationToken);
    }

    private static async Task<IResult> AcknowledgeCommandAsync(
        long runId,
        long commandId,
        HttpRequest request,
        IAssignedRunLease assigned,
        IWorkerControlPlaneForwarder forwarder,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, cancellationToken);
        if (ReadFence(body) is not { } fence)
        {
            return InvalidFenceBody();
        }

        if (Refuse(runId, fence.LeaseId, fence.LeaseEpoch, assigned, timeProvider) is { } refusal)
        {
            return refusal;
        }

        return await ForwardAsync(
            token => forwarder.AcknowledgeCommandAsync(runId, commandId, body, token),
            cancellationToken);
    }

    /// <summary>
    /// The registration heartbeat the Supervisor already makes. It is not run-scoped, so it presents no tuple: the
    /// Worker simply sends its own heartbeat with its own identity and returns the Control Plane's answer unchanged.
    /// SPEC §19, ADR-0025.
    /// </summary>
    private static Task<IResult> HeartbeatAsync(
        IWorkerControlPlaneForwarder forwarder,
        CancellationToken cancellationToken) =>
        ForwardAsync(forwarder.HeartbeatAsync, cancellationToken);

    private static IResult? Refuse(
        long runId,
        long leaseId,
        long leaseEpoch,
        IAssignedRunLease assigned,
        TimeProvider timeProvider)
    {
        var fence = assigned.Check(runId, leaseId, leaseEpoch, timeProvider.GetUtcNow());
        return fence is LeaseFence.Accepted
            ? null
            : Results.Problem(
                title: "Lease fence refused",
                detail: fence switch
                {
                    LeaseFence.StaleEpoch =>
                        $"The presented lease epoch {leaseEpoch.ToString(CultureInfo.InvariantCulture)} is not the epoch this Worker holds for run {runId.ToString(CultureInfo.InvariantCulture)}.",
                    LeaseFence.WrongWorker =>
                        $"Lease {leaseId.ToString(CultureInfo.InvariantCulture)} is not the lease this Worker holds for run {runId.ToString(CultureInfo.InvariantCulture)}.",
                    LeaseFence.Lapsed =>
                        $"This Worker holds no live lease for run {runId.ToString(CultureInfo.InvariantCulture)} at epoch {leaseEpoch.ToString(CultureInfo.InvariantCulture)}.",
                    _ => "The presented tuple is not the lease this Worker holds.",
                },
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?>
                {
                    ["reason"] = "LeaseRefused",
                    ["fence"] = fence.ToString(),
                    ["runId"] = runId,
                    ["leaseId"] = leaseId,
                    ["leaseEpoch"] = leaseEpoch,
                });
    }

    private static async Task<IResult> ForwardAsync(
        Func<CancellationToken, Task<ControlPlaneForwardedResponse>> send,
        CancellationToken cancellationToken)
    {
        try
        {
            return new ControlPlaneForwardedResult(await send(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The Control Plane could not be reached. This is a transport failure, not a fence decision, and it must
            // not be mistaken for one: a Supervisor retries an unavailable answer and stops on a fenced one.
            // SPEC §19 LC-09.
            return Results.Problem(
                title: "Control Plane unavailable",
                detail: "The Worker could not reach the Control Plane while making the assigned run's call.",
                statusCode: StatusCodes.Status502BadGateway,
                extensions: new Dictionary<string, object?> { ["reason"] = "ControlPlaneUnavailable" });
        }
    }

    private static IResult InvalidFenceBody() =>
        Invalid("A run-scoped call must present a JSON body with the numeric 'leaseId' and 'leaseEpoch' it holds.");

    private static IResult Invalid(string detail) =>
        Results.Problem(
            title: "Invalid control-surface request",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: new Dictionary<string, object?> { ["reason"] = "InvalidRequest" });

    private static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);

        return await reader.ReadToEndAsync(cancellationToken);
    }

    /// <summary>
    /// Reads the tuple from the body without rewriting it. The original text is what the Worker forwards, so the
    /// Control Plane's own validation (including unknown fields) still decides whether the body is acceptable.
    /// </summary>
    private static (long LeaseId, long LeaseEpoch)? ReadFence(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind is not JsonValueKind.Object)
            {
                return null;
            }

            var root = document.RootElement;
            if (!TryReadNumber(root, "leaseId", out var leaseId) || leaseId <= 0
                || !TryReadNumber(root, "leaseEpoch", out var leaseEpoch))
            {
                return null;
            }

            return (leaseId, leaseEpoch);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadNumber(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var property)
            && property.ValueKind is JsonValueKind.Number
            && property.TryGetInt64(out value);
    }

    private static bool TryReadPositive(IEnumerable<string?> values, out long value) =>
        TryReadLong(values, out value) && value > 0;

    private static bool TryReadLong(IEnumerable<string?> values, out long value)
    {
        value = 0;
        return values.FirstOrDefault() is { } text
            && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
