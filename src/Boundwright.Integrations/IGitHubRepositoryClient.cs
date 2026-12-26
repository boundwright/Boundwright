namespace Boundwright.Integrations;

/// <summary>
/// The read-only GitHub surface the Control Plane uses to observe what a run actually produced. It mints with the
/// same <see cref="IGitHubTokenBroker"/> attempt path as a lease claim, so the observation has exactly the
/// repository and permissions the run itself had and no second credential path exists. SPEC §18.1, ADR-0039.
/// </summary>
public interface IGitHubRepositoryClient
{
    /// <summary>
    /// Reads <paramref name="branch"/> in <paramref name="repositoryUrl"/>, then the open pull request for that
    /// branch and the checks on its head SHA. A value that cannot be read is reported as
    /// <see cref="GitHubRepositoryObservationOutcome.Unavailable"/> with a safe reason, never as an empty SHA.
    /// </summary>
    Task<GitHubRepositoryObservationOutcome> ObserveAsync(
        string? repositoryUrl,
        string? branch,
        CancellationToken cancellationToken);
}
