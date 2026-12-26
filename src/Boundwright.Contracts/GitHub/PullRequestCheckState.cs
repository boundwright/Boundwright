namespace Boundwright.Contracts.GitHub;

/// <summary>
/// The state of the checks on a pull request's head SHA, as the platform observed it on GitHub. It is a
/// closed vocabulary because it is a wire value and a column: a reader switches on it, and a name outside
/// this set must be a compile error rather than a row somebody inserted. Deciding consensus from this state
/// is deliberately not done here. SPEC §12.3.
/// </summary>
public enum PullRequestCheckState
{
    /// <summary>No check has run on the SHA, or the platform could not read one.</summary>
    Unknown,

    /// <summary>At least one check is queued or running, and none has failed.</summary>
    Pending,

    /// <summary>Every check completed successfully, or was neutral or skipped.</summary>
    Success,

    /// <summary>At least one check completed with a failure conclusion.</summary>
    Failure,
}
