namespace Boundwright.Worker.Runtime;

/// <summary>
/// The runtime-neutral part of the environment contract between the Worker and the attempt's containers. It names the
/// Secret keys and the variables whose meaning is the platform's own, so a render test and the renderer cannot drift on a
/// spelling (SPEC §17 SEC-06).
/// </summary>
/// <remarks>
/// A variable whose name belongs to a coding runtime — <c>PI_API_KEY</c>, <c>PI_MODEL</c>, Codex's <c>CODEX_HOME</c> — is
/// deliberately not here. Those names are one image's contract, not the platform's: Pi reads the attempt token from a
/// generated <c>models.json</c> it builds from <c>PI_*</c>, Codex reads a mounted credential file and none of them, and a
/// Copilot image will differ again. Each runtime's own names live in its <see cref="IAgentRuntimeEnvironment"/> instead.
/// </remarks>
public static class WorkspaceAgentEnvironment
{
    public const string InstallationToken = "GITHUB_TOKEN";
    public const string RepositoryUrl = "REPOSITORY_URL";
    public const string RepositoryBranch = "REPOSITORY_BRANCH";
    public const string TaskId = "BOUNDWRIGHT_TASK_ID";
    public const string RequirementsRevision = "BOUNDWRIGHT_REQUIREMENTS_REVISION";
    public const string HttpProxy = "HTTP_PROXY";
    public const string HttpsProxy = "HTTPS_PROXY";
    public const string NoProxy = "NO_PROXY";

    public const string AttemptTokenSecretKey = "attempt-token";
    public const string InstallationTokenSecretKey = "installation-token";
    public const string ControlSurfaceCapabilitySecretKey = "control-surface-capability";
}
