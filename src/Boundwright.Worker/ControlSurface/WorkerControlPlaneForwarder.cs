using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Boundwright.ControlPlaneClients;
using Boundwright.Shared;

namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// Makes the Control Plane call an assigned Supervisor asked for, using only the Worker's credential. The response is
/// returned byte-for-byte in body and unchanged in status, because a fenced report and an idempotent repeat are
/// decisions the Supervisor already knows how to map. SPEC §11.3, ADR-0045.
/// </summary>
public sealed class WorkerControlPlaneForwarder(
    HttpClient http,
    WorkerControlPlaneOptions options) : IWorkerControlPlaneForwarder
{
    public Task<ControlPlaneForwardedResponse> ReportStartedAsync(
        long runId,
        string body,
        CancellationToken cancellationToken) =>
        PostAsync(RunPath(runId, "started"), body, cancellationToken);

    public Task<ControlPlaneForwardedResponse> ReportFinishedAsync(
        long runId,
        string body,
        CancellationToken cancellationToken) =>
        PostAsync(RunPath(runId, "finished"), body, cancellationToken);

    public Task<ControlPlaneForwardedResponse> PullCommandsAsync(
        long runId,
        long leaseId,
        long leaseEpoch,
        long afterSequence,
        int? max,
        CancellationToken cancellationToken)
    {
        var path = RunPath(runId, "commands")
            + $"?leaseId={leaseId.ToString(CultureInfo.InvariantCulture)}"
            + $"&leaseEpoch={leaseEpoch.ToString(CultureInfo.InvariantCulture)}"
            + $"&afterSequence={afterSequence.ToString(CultureInfo.InvariantCulture)}";

        if (max is { } batch)
        {
            path += $"&max={batch.ToString(CultureInfo.InvariantCulture)}";
        }

        return SendAsync(new HttpRequestMessage(HttpMethod.Get, Resolve(path)), cancellationToken);
    }

    public Task<ControlPlaneForwardedResponse> AcknowledgeCommandAsync(
        long runId,
        long commandId,
        string body,
        CancellationToken cancellationToken) =>
        PostAsync(
            RunPath(runId, $"commands/{commandId.ToString(CultureInfo.InvariantCulture)}/acknowledgement"),
            body,
            cancellationToken);

    public Task<ControlPlaneForwardedResponse> HeartbeatAsync(CancellationToken cancellationToken) =>
        SendAsync(
            new HttpRequestMessage(
                HttpMethod.Post,
                Resolve($"v1/workers/{Uri.EscapeDataString(options.WorkerId)}/heartbeat")),
            cancellationToken);

    private Task<ControlPlaneForwardedResponse> PostAsync(
        string path,
        string body,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Resolve(path))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        return SendAsync(request, cancellationToken);
    }

    private async Task<ControlPlaneForwardedResponse> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using (request)
        {
            // The Worker's own credential, never one the Supervisor presented. A caller that supplies an
            // Authorization header reaches no code that reads it, which is what makes the surface safe to expose to
            // an untrusted container. SPEC §6.2, ADR-0045.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return new ControlPlaneForwardedResponse(
                response.StatusCode,
                response.Content.Headers.ContentType?.ToString(),
                body);
        }
    }

    private string RunPath(long runId, string suffix) =>
        $"v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/{suffix}";

    private string Resolve(string path) => EndpointUrl.Resolve(options.BaseUrl!, path).AbsoluteUri;
}
