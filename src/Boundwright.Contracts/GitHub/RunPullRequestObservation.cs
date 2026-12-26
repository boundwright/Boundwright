namespace Boundwright.Contracts.GitHub;

/// <summary>
/// What the platform itself read from GitHub about a run's branch and open pull request. It is an
/// observation, never an agent's claim: the branch head SHA, and the pull request's identity, head SHA, and
/// check state were read with the run's installation token. SPEC §11.4, §12.3.
/// </summary>
/// <param name="BranchHeadSha">The head SHA of the branch the run was bound to.</param>
/// <param name="PullRequestNumber">The open pull request's number, or null when the branch has no open one.</param>
/// <param name="PullRequestUrl">The pull request's browser URL, or null when there is no open one.</param>
/// <param name="PullRequestHeadSha">The pull request's head SHA, or null when there is no open one.</param>
/// <param name="CheckState">The checks on <paramref name="PullRequestHeadSha"/>, or <see cref="PullRequestCheckState.Unknown"/> when there is no pull request.</param>
/// <param name="ObservedAt">When GitHub answered, so a newer observation can replace an older one.</param>
public sealed record RunPullRequestObservation(
    string BranchHeadSha,
    int? PullRequestNumber,
    string? PullRequestUrl,
    string? PullRequestHeadSha,
    PullRequestCheckState CheckState,
    DateTimeOffset ObservedAt);

/// <summary>
/// The platform's full record of one run's pull-request observation: either the observation itself, or the
/// reason it could not be made. The two are exclusive, so a caller can never mistake an unavailable read
/// for a branch with no pull request. SPEC §12.3, LC-06.
/// </summary>
/// <param name="Observation">The observation, or null when GitHub could not be read.</param>
/// <param name="UnavailableReason">Why the observation is absent, or null when it succeeded.</param>
/// <param name="AttemptedAt">The last instant an observation was attempted, whether or not it succeeded.</param>
public sealed record RunPullRequestState(
    RunPullRequestObservation? Observation,
    string? UnavailableReason,
    DateTimeOffset? AttemptedAt);
