namespace Boundwright.Contracts.GitHub;

/// <summary>
/// The answer <see cref="ReviewConsensus.Decide"/> reaches from GitHub's reviews, the observed head SHA, and the
/// check state. It is a closed vocabulary because the caller acts on every value; an unlisted state would be a
/// verdict the loop silently ignores.
/// </summary>
public enum ReviewConsensusDecision
{
    /// <summary>No decisive review, a still-pending check, or a non-decisive comment: keep waiting.</summary>
    AwaitingVerdict,

    /// <summary>The latest decisive review targeted a different SHA than the one observed now. Ignore it.</summary>
    StaleVerdict,

    /// <summary>An approval on the current head SHA, with the required check green on that SHA.</summary>
    Approved,

    /// <summary>A review that requested changes, or an approval whose required check failed.</summary>
    ChangesRequested,
}
