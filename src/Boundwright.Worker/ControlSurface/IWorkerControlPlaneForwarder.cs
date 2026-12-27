namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// The Control Plane calls the Worker makes on an assigned Supervisor's behalf. Every method uses the Worker's own
/// credential; no method accepts a caller-supplied identity or token. SPEC §6.2, ADR-0045.
/// </summary>
public interface IWorkerControlPlaneForwarder
{
    Task<ControlPlaneForwardedResponse> ReportStartedAsync(
        long runId,
        string body,
        CancellationToken cancellationToken);

    Task<ControlPlaneForwardedResponse> ReportFinishedAsync(
        long runId,
        string body,
        CancellationToken cancellationToken);

    Task<ControlPlaneForwardedResponse> PullCommandsAsync(
        long runId,
        long leaseId,
        long leaseEpoch,
        long afterSequence,
        int? max,
        CancellationToken cancellationToken);

    Task<ControlPlaneForwardedResponse> AcknowledgeCommandAsync(
        long runId,
        long commandId,
        string body,
        CancellationToken cancellationToken);

    Task<ControlPlaneForwardedResponse> HeartbeatAsync(CancellationToken cancellationToken);
}
