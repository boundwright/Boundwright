using System.Globalization;
using System.Text.RegularExpressions;

namespace Boundwright.Worker;

/// <summary>
/// The operator's choice of agent runtime and the Job shape it runs in. It is a separate section from the workspace
/// template because an attempt namespace can exist without an agent — the Worker's own tests do that — while starting an
/// agent needs an image and means the run is now executing (SPEC §16.7, §16.8).
/// </summary>
/// <remarks>
/// <see cref="Enabled"/> is the switch and the only one. An image set with the switch off is configuration an operator has
/// not turned on; treating it as an implicit enable would make an explicit off-value do nothing, and would let a tag-only
/// image reach a Job through the branch the validation does not cover.
/// </remarks>
public sealed partial class WorkspaceAgentOptions
{
    public const string SectionName = "Worker:Workspace:Agent";

    /// <summary>
    /// Whether the Worker creates the attempt Job. Off by default: a Worker that provisions a namespace but starts no
    /// agent is what the existing tests and a Control-Plane-only setup expect, and starting an image is a decision an
    /// operator makes explicitly.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The agent image, pinned by digest (<c>name@sha256:</c> plus 64 hex characters). Required when enabled: a re-pointed
    /// tag would change what an attempt runs without a change in Git (SEC-08).
    /// </summary>
    public string? Image { get; set; }

    /// <summary>The entrypoint the image documents. Empty keeps the image's own <c>ENTRYPOINT</c>.</summary>
    public string Command { get; set; } = "/usr/local/bin/boundwright-entrypoint";

    /// <summary>The workspace mount inside the agent container.</summary>
    public string WorkspacePath { get; set; } = "/workspace";

    /// <summary>Retries before the Job is Failed. Zero is allowed: one attempt, no retry.</summary>
    public int BackoffLimit { get; set; } = 1;

    /// <summary>The uid the agent runs as; the image's own, so the shared workspace has one owner.</summary>
    public long RunAsUser { get; set; } = 10001;

    /// <summary>
    /// Extra seconds added to the Job's <c>activeDeadlineSeconds</c> beyond the run's remaining deadline. The run
    /// deadline is the application boundary; the reserve keeps the Job's outer fuse from killing the Pod while a
    /// finalization or checkpoint is still inside its bounded grace window (SPEC §16.8).
    /// </summary>
    public int FinalizationReserveSeconds { get; set; } = 300;

    /// <summary>
    /// The Pod's termination grace, set explicitly so a normal stop cannot consume the Worker's whole
    /// <see cref="WorkspaceOptions.StopTimeout"/>. It must be strictly below that timeout; startup validation checks the
    /// two together (SPEC §16.8).
    /// </summary>
    public int TerminationGracePeriodSeconds { get; set; } = 20;

    /// <summary>
    /// The startup rule for an enabled agent: every field the rendered Job needs is present and usable. Kept here so the
    /// host and a test use one predicate, and so a value the API server would reject at apply is a startup failure rather
    /// than an attempt that retries forever (SPEC §19, SEC-08).
    /// </summary>
    public static bool SatisfiesEnabledRequirements(WorkspaceAgentOptions agent) =>
        !agent.Enabled
        || (!string.IsNullOrWhiteSpace(agent.Image)
            && IsDigestPinned(agent.Image)
            && !string.IsNullOrWhiteSpace(agent.WorkspacePath)
            && agent.WorkspacePath.StartsWith('/')
            && agent.RunAsUser > 0
            && agent.BackoffLimit >= 0
            && agent.FinalizationReserveSeconds >= 0
            && agent.TerminationGracePeriodSeconds > 0);

    /// <summary>
    /// Whether <paramref name="image"/> names an immutable digest: <c>name@sha256:</c> followed by exactly 64 lowercase
    /// hex characters. A prefix test on <c>@sha256:</c> alone accepts <c>repo@sha256:</c> and a truncated digest, both of
    /// which produce an image that can never resolve (SEC-08).
    /// </summary>
    public static bool IsDigestPinned(string? image) =>
        image is not null && DigestImage().IsMatch(image);

    /// <summary>The operator-facing refusal used by startup validation.</summary>
    public const string EnabledRequirementsMessage =
        "Worker:Workspace:Agent with Enabled=true requires Image of the form name@sha256:<64 hex>, a WorkspacePath that "
        + "starts with '/', a positive RunAsUser, a non-negative BackoffLimit, a non-negative FinalizationReserveSeconds, "
        + "and a positive TerminationGracePeriodSeconds (SEC-08, SPEC §19).";

    [GeneratedRegex(@"^[^\s@]+@sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigestImage();
}
