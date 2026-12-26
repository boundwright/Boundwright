using Boundwright.Contracts.Tasks;

namespace Boundwright.ControlPlane.Persistence;

/// <summary>
/// The persisted row for one round of the dev↔review loop. Its composite key is the durable uniqueness rule:
/// one row per <c>(TaskId, RequirementsRevision, Round)</c>, so a restart resumes the same round and two Control
/// Plane instances cannot mint two rounds from one observed state. SPEC §5 step 9, §11.1.
/// </summary>
public sealed class TaskIterationRecord
{
    public long TaskId { get; set; }
    public long RequirementsRevision { get; set; }
    public long Round { get; set; }

    /// <summary>The developer run that implemented this round.</summary>
    public long DevRunId { get; set; }

    /// <summary>The reviewer run for this round, or null until the platform starts one.</summary>
    public long? ReviewerRunId { get; set; }

    /// <summary>The pull request the reviewer was pointed at.</summary>
    public int? PullRequestNumber { get; set; }

    /// <summary>The head SHA the reviewer started against.</summary>
    public string? ReviewTargetSha { get; set; }

    public ReviewVerdict? Verdict { get; set; }
    public TaskIterationOutcome? Outcome { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public TaskIteration ToDomain() => new()
    {
        TaskId = TaskId,
        RequirementsRevision = RequirementsRevision,
        Round = Round,
        DevRunId = DevRunId,
        ReviewerRunId = ReviewerRunId,
        PullRequestNumber = PullRequestNumber,
        ReviewTargetSha = ReviewTargetSha,
        Verdict = Verdict,
        Outcome = Outcome,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}
