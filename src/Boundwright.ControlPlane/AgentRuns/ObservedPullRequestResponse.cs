using Boundwright.Contracts.GitHub;

namespace Boundwright.ControlPlane.AgentRuns;

/// <summary>
/// The observed pull request on the inspection body. Every value here was read from GitHub, not reported by the
/// agent; a branch with no open pull request has <see cref="Number"/>, <see cref="Url"/>, and <see cref="HeadSha"/>
/// null while <see cref="BranchHeadSha"/> is still present. SPEC §11.4, §12.3.
/// </summary>
public sealed record ObservedPullRequestResponse(
    string BranchHeadSha,
    int? Number,
    string? Url,
    string? HeadSha,
    PullRequestCheckState CheckState,
    DateTimeOffset ObservedAt)
{
    public static ObservedPullRequestResponse FromDomain(RunPullRequestObservation observation) => new(
        observation.BranchHeadSha,
        observation.PullRequestNumber,
        observation.PullRequestUrl,
        observation.PullRequestHeadSha,
        observation.CheckState,
        observation.ObservedAt);
}
