using Boundwright.Integrations;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// A scripted GitHub read. Each call dequeues one outcome and records what it was asked, so the store's overwrite
/// and failure paths are observable without a real repository or a private key.
/// </summary>
internal sealed class ScriptedGitHubRepositoryClient : IGitHubRepositoryClient
{
    private readonly Queue<GitHubRepositoryObservationOutcome> outcomes = new();

    public List<(string? RepositoryUrl, string? Branch)> Calls { get; } = [];

    public void Enqueue(GitHubRepositoryObservationOutcome outcome) => outcomes.Enqueue(outcome);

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
}
