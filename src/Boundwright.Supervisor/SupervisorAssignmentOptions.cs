using System.Globalization;
using Boundwright.ControlPlaneClients;

namespace Boundwright.Supervisor;

/// <summary>
/// The run the Worker assigned this Supervisor, read before the host starts. A Supervisor never claims; the Worker
/// holds the lease and hands the tuple in, so an absent assignment is a startup refusal rather than a quiet idle.
/// SPEC §11.3, §19 LC-09, ADR-0045.
/// </summary>
/// <remarks>
/// The section is <c>Supervisor:Assignment</c>. The fields are the lease the Worker claimed: its
/// <c>(runId, leaseId, leaseEpoch)</c> fence plus the attempt's task, repository, instruction, and credentials. The
/// Supervisor still holds no Control Plane credential; the capability that authenticates it to the Worker lives in
/// <see cref="SupervisorControlSurfaceOptions"/>.
/// </remarks>
public sealed class SupervisorAssignmentOptions
{
    public const string SectionName = "Supervisor:Assignment";

    /// <summary>The run the Worker holds. A non-positive id is not an assignment. SPEC §11.3.</summary>
    public long RunId { get; set; }

    /// <summary>The Worker's live lease for <see cref="RunId"/>.</summary>
    public long LeaseId { get; set; }

    /// <summary>The fencing epoch the Worker holds, so a stale Supervisor is refused before a call leaves the cluster.</summary>
    public long LeaseEpoch { get; set; }

    /// <summary>When the Worker's lease expires. Required: an assignment with no expiry cannot be fenced.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public long TaskId { get; set; }

    public long RequirementsRevision { get; set; }

    public string AttemptId { get; set; } = string.Empty;

    public string RepositoryUrl { get; set; } = string.Empty;

    public string Branch { get; set; } = string.Empty;

    public string Instruction { get; set; } = string.Empty;

    /// <summary>The attempt-scoped Gateway credential. Never the provider key. LLM-01.</summary>
    public string? AttemptToken { get; set; }

    /// <summary>
    /// A file whose contents are the attempt token, read once at startup and preferred over
    /// <see cref="AttemptToken"/>. The Worker projects the token through the per-attempt Secret, so the assigned
    /// Supervisor receives it as a file rather than the environment. SPEC §17 SEC-06, ADR-0045.
    /// </summary>
    public string? AttemptTokenFile { get; set; }

    /// <summary>The attempt-scoped steering key written into the session's agent directory. ADR-0043.</summary>
    public string? SteerKey { get; set; }

    /// <summary>
    /// A file whose contents are the attempt's steering key, read once at startup and preferred over
    /// <see cref="SteerKey"/>. It is written to the session's agent directory for the Pi extension. ADR-0043,
    /// ADR-0045.
    /// </summary>
    public string? SteerKeyFile { get; set; }

    /// <summary>The run's absolute deadline, when the lease carries one. SPEC §16.8, ADR-0027.</summary>
    public DateTimeOffset? Deadline { get; set; }

    /// <summary>
    /// Reads <see cref="SectionName"/> and refuses an incomplete assignment. Called before the host is built, so a
    /// Supervisor with nothing assigned fails at startup instead of starting and claiming. SPEC §19 LC-09, ADR-0045.
    /// </summary>
    public static SupervisorAssignmentOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<SupervisorAssignmentOptions>()
            ?? new SupervisorAssignmentOptions();

        // Credential files win over inline values for the same reason the capability file does: a mounted Secret is
        // not in /proc/<pid>/environ, cannot be inherited by a child, and appears in no `docker inspect` output.
        // SPEC §17 SEC-06, ADR-0045.
        if (!string.IsNullOrWhiteSpace(options.AttemptTokenFile))
        {
            options.AttemptToken = ReadSecret(options.AttemptTokenFile);
        }

        if (!string.IsNullOrWhiteSpace(options.SteerKeyFile))
        {
            options.SteerKey = ReadSecret(options.SteerKeyFile);
        }

        var missing = new List<string>();
        if (options.RunId <= 0)
        {
            missing.Add(nameof(RunId));
        }

        if (options.LeaseId <= 0)
        {
            missing.Add(nameof(LeaseId));
        }

        if (options.LeaseEpoch <= 0)
        {
            missing.Add(nameof(LeaseEpoch));
        }

        if (options.LeaseExpiresAt is null)
        {
            missing.Add(nameof(LeaseExpiresAt));
        }

        if (string.IsNullOrWhiteSpace(options.AttemptId))
        {
            missing.Add(nameof(AttemptId));
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{SectionName} is required in assigned mode; missing {string.Join(", ", missing)}. A Supervisor must not start without the run the Worker assigned it (SPEC §19 LC-09, ADR-0045)."));
        }

        return options;
    }

    private static string ReadSecret(string path) =>
        File.ReadAllText(path, System.Text.Encoding.UTF8).Trim();

    /// <summary>
    /// The assignment as the lease the Worker holds. The tuple is what every Worker-surface call presents, and the
    /// remaining fields are what the runtime adapter starts from. A missing expiry is impossible after <see cref="Bind"/>.
    /// </summary>
    public WorkerLease ToLease()
    {
        if (LeaseExpiresAt is not { } expiresAt)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(LeaseExpiresAt)} is required; use {nameof(Bind)} before building the lease.");
        }

        return new WorkerLease(
            LeaseId,
            RunId,
            LeaseEpoch,
            expiresAt,
            AttemptId: AttemptId,
            TaskId: TaskId,
            RequirementsRevision: RequirementsRevision,
            RepositoryUrl: RepositoryUrl,
            Branch: Branch,
            Instruction: Instruction,
            AttemptToken: AttemptToken,
            SteerKey: SteerKey,
            Deadline: Deadline);
    }
}
