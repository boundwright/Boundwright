namespace Boundwright.Worker;

/// <summary>
/// The one environment contract between the Worker and the attempt's containers. It names the Secret keys and the exact
/// variables the Job sets, so a render test and the renderer cannot drift on a spelling (SPEC §17 SEC-06).
/// </summary>
/// <remarks>
/// The attempt token is presented as <c>PI_API_KEY</c> because the image's entrypoint already writes that value into
/// the per-session <c>models.json</c> presented to the Gateway. It is the opaque attempt credential, never the
/// upstream provider key (LLM-01). The installation token is <c>GITHUB_TOKEN</c>, which the entrypoint uses for
/// <c>git</c> and <c>gh</c>.
/// </remarks>
public static class WorkspaceAgentEnvironment
{
    public const string AttemptToken = "PI_API_KEY";
    public const string InstallationToken = "GITHUB_TOKEN";
    public const string GatewayBaseUrl = "PI_BASE_URL";
    public const string TaskId = "BOUNDWRIGHT_TASK_ID";
    public const string RequirementsRevision = "BOUNDWRIGHT_REQUIREMENTS_REVISION";
    public const string HttpProxy = "HTTP_PROXY";
    public const string HttpsProxy = "HTTPS_PROXY";
    public const string NoProxy = "NO_PROXY";
    public const string ControlSurfaceCapability = "BOUNDWRIGHT_CONTROL_SURFACE_CAPABILITY";

    public const string AttemptTokenSecretKey = "attempt-token";
    public const string InstallationTokenSecretKey = "installation-token";
    public const string ControlSurfaceCapabilitySecretKey = "control-surface-capability";
}
