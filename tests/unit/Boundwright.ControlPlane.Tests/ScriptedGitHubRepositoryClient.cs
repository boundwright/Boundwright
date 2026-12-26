using Boundwright.Integrations;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// A scripted GitHub read. Each call dequeues one outcome and records what it was asked, so the store's overwrite
/// and failure paths are observable without a real repository or a private key.
/// </summary>
internal sealed class ScriptedGitHubRepositoryClient : IGitHubRepositoryClient
{
    private readonly Queue<GitHubRepositoryObservationOutcome> outcomes = new();
    private readonly Queue<GitHubPullRequestReviewOutcome> reviewOutcomes = new();

    public List<(string? RepositoryUrl, string? Branch)> Calls { get; } = [];

    public List<(string? RepositoryUrl, int PullRequestNumber)> ReviewCalls { get; } = [];

    public void Enqueue(GitHubRepositoryObservationOutcome outcome) => outcomes.Enqueue(outcome);

    public void EnqueueReview(GitHubPullRequestReviewOutcome outcome) => reviewOutcomes.Enqueue(outcome);

    public Task<GitHubRepositoryObservationOutcome> ObserveAsync(
        string? repositoryUrl,
        string? branch,
        CancellationToken cancellationToken)
    {
        Calls.Add((repositoryUrl, branch));

        return Task.FromResult(outcomes.Count > 0
            ? outcomes.Dequeue()
            : new GitHubRepositoryObservationOutcome.Unavailable("No scripted observation."));
    }

    public Task<GitHubPullRequestReviewOutcome> ReadReviewContextAsync(
        string? repositoryUrl,
        int pullRequestNumber,
        CancellationToken cancellationToken)
    {
        ReviewCalls.Add((repositoryUrl, pullRequestNumber));

        return Task.FromResult(reviewOutcomes.Count > 0
            ? reviewOutcomes.Dequeue()
            : new GitHubPullRequestReviewOutcome.Unavailable("No scripted review context."));
    }
}
