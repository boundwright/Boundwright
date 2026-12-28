using System.Net;

namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// One answer from the Control Plane, preserved as status, content type, and body bytes. The Worker forwards a
/// decision unchanged — a <c>409</c> fence or a <c>200</c> with the run's state — so the Supervisor's existing
/// outcome mapping does not need a Worker-specific translation. SPEC §11.3, ADR-0045.
/// </summary>
public sealed record ControlPlaneForwardedResponse(HttpStatusCode StatusCode, string? ContentType, byte[] Body);
