using Boundwright.Contracts.GitHub;

namespace Boundwright.Integrations;

/// <summary>
/// The open pull request GitHub reported for a run's bound branch, read rather than accepted from the agent.
/// SPEC §11.4, §12.3.
/// </summary>
/// <param name="Number">The pull request's number.</param>
/// <param name="Url">The browser URL GitHub returned.</param>
/// <param name="HeadSha">The pull request's head SHA, which may differ from the branch SHA if it was force-pushed.</param>
/// <param name="CheckState">The checks on <paramref name="HeadSha"/>.</param>
public sealed record GitHubPullRequest(
    int Number,
    string Url,
    string HeadSha,
    PullRequestCheckState CheckState);
