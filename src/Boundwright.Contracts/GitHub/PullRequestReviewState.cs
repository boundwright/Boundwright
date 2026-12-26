namespace Boundwright.Contracts.GitHub;

/// <summary>
/// The state GitHub reports for one pull-request review. It is a closed vocabulary because it is both a wire value
/// and a fact the consensus rule switches on; an unrecognised GitHub state is mapped to <see cref="Unknown"/>
/// rather than being guessed at. SPEC §5 steps 7–9, §12.3.
/// </summary>
public enum PullRequestReviewState
{
    /// <summary>GitHub returned a state this platform does not understand, or no state at all.</summary>
    Unknown,

    /// <summary>The review is still pending and has not been submitted.</summary>
    Pending,

    /// <summary>The reviewer commented without approving or requesting changes.</summary>
    Commented,

    /// <summary>The reviewer approved the commit the review targets.</summary>
    Approved,

    /// <summary>The reviewer requested changes to the commit the review targets.</summary>
    ChangesRequested,

    /// <summary>GitHub dismissed the review, so its verdict is no longer in force.</summary>
    Dismissed,
}
