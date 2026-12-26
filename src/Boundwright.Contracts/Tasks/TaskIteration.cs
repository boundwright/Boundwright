namespace Boundwright.Contracts.Tasks;

/// <summary>
/// One durable round of the dev↔review loop, keyed by the task, the requirements revision it executes, and the
/// round number. It is the only place the loop reads what happened; there is no in-memory round counter, so a
/// restart resumes the same round and two Control Plane instances see the same row. SPEC §5 step 9, §11.1.
/// </summary>
/// <remarks>
/// A round names the developer run that implemented it and, once started, the reviewer run that judged it. The
/// reviewed target SHA and the pull-request number are recorded when the reviewer starts, so the reviewer's
/// instruction and the audit trail name the same evidence. <see cref="Verdict"/> is set only after the platform
/// read GitHub's decisive review; <see cref="Outcome"/> records a stop that is not a verdict, such as the round cap,
/// a superseding requirements revision, or a permanent review-read refusal.
/// </remarks>
public sealed record TaskIteration
{
    public required long TaskId { get; init; }

    /// <summary>The immutable requirements revision this round executes. SPEC §11.1.</summary>
    public required long RequirementsRevision { get; init; }

    /// <summary>The round number, dense from 1 within one requirements revision.</summary>
    public required long Round { get; init; }

    /// <summary>The developer run that implemented this round.</summary>
    public required long DevRunId { get; init; }

    /// <summary>The reviewer run the platform started for this round, or null until it starts.</summary>
    public long? ReviewerRunId { get; init; }

    /// <summary>The pull request the reviewer was pointed at, or null until the reviewer starts.</summary>
    public int? PullRequestNumber { get; init; }

    /// <summary>The head SHA the reviewer started against, or null until the reviewer starts.</summary>
    public string? ReviewTargetSha { get; init; }

    /// <summary>The verdict read from GitHub, or null while the round is still waiting for one.</summary>
    public ReviewVerdict? Verdict { get; init; }

    /// <summary>A stop that is not a verdict, such as the configured round cap. No further run is created.</summary>
    public TaskIterationOutcome? Outcome { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}
