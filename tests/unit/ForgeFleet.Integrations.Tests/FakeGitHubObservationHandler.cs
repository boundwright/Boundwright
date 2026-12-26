using System.Net;
using System.Text;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// Stands in for the GitHub REST endpoints the observer reads. Each call is recorded so a test can assert the
/// repository, branch, and credential it asked with, and each response can be turned into a failure independently.
/// </summary>
public sealed class FakeGitHubObservationHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public string BranchSha { get; set; } = new('a', 40);

    public string PullRequestsJson { get; set; } =
        """[{ "number": 7, "html_url": "https://github.com/acme/repo/pull/7", "head": { "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" } }]""";

    public string CheckRunsJson { get; set; } =
        """{ "total_count": 1, "check_runs": [{ "status": "completed", "conclusion": "success" }] }""";

    public HttpStatusCode BranchStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode PullRequestsStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode ChecksStatusCode { get; set; } = HttpStatusCode.OK;

    public Exception? ThrowOnSend { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (ThrowOnSend is { } exception)
        {
            return Task.FromException<HttpResponseMessage>(exception);
        }

        var path = request.RequestUri!.AbsolutePath;
        var status = HttpStatusCode.OK;
        var body = "{}";

        if (path.Contains("/git/ref/heads/", StringComparison.Ordinal))
        {
            status = BranchStatusCode;
            body = $$"""{ "object": { "sha": "{{BranchSha}}" } }""";
        }
        else if (path.Contains("/pulls", StringComparison.Ordinal))
        {
            status = PullRequestsStatusCode;
            body = PullRequestsJson;
        }
        else if (path.Contains("/check-runs", StringComparison.Ordinal))
        {
            status = ChecksStatusCode;
            body = CheckRunsJson;
        }

        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }
}
