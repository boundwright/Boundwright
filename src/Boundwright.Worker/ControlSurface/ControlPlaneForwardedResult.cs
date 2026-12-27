using Microsoft.AspNetCore.Http;

namespace Boundwright.Worker.ControlSurface;

/// <summary>
/// Writes a forwarded Control Plane answer without re-serializing it: the status, content type, and body bytes are
/// the Control Plane's, so a Supervisor sees the same decision through the Worker that it would see directly.
/// SPEC §11.3, ADR-0045.
/// </summary>
public sealed class ControlPlaneForwardedResult(ControlPlaneForwardedResponse response) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        httpContext.Response.StatusCode = (int)response.StatusCode;

        if (!string.IsNullOrWhiteSpace(response.ContentType))
        {
            httpContext.Response.ContentType = response.ContentType;
        }

        if (response.Body.Length > 0)
        {
            await httpContext.Response.Body.WriteAsync(response.Body, httpContext.RequestAborted);
        }
    }
}
