using System.Net;
using System.Text;

namespace Boundwright.Integrations.Tests;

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

    public string PullRequestJson { get; set; } =
        """{ "number": 7, "head": { "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" } }""";

    /// <summary>Optional per-read pull-request bodies, so a test can move the head between two reads.</summary>
    public Queue<string> PullRequestResponses { get; } = new();

    public string Diff { get; set; } = "diff --git a/a.cs b/a.cs";

    public string ReviewsJson { get; set; } =
        """[{ "id": 1, "user": { "login": "octocat" }, "state": "APPROVED", "commit_id": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "body": "Looks good", "submitted_at": "2026-12-01T00:00:00Z" }]""";

    public string ReviewCommentsJson { get; set; } =
        """[{ "id": 2, "user": { "login": "octocat" }, "path": "src/Parser.cs", "line": 12, "body": "Nit", "created_at": "2026-12-01T00:01:00Z" }]""";

    /// <summary>Per-page check-run bodies, keyed by the <c>page</c> query value. Empty uses <see cref="CheckRunsJson"/>.</summary>
    public Dictionary<int, string> CheckRunsPages { get; } = [];

    /// <summary>Per-page review bodies, keyed by the <c>page</c> query value. Empty uses <see cref="ReviewsJson"/>.</summary>
    public Dictionary<int, string> ReviewPages { get; } = [];

    /// <summary>Per-page review-comment bodies. Empty uses <see cref="ReviewCommentsJson"/>.</summary>
    public Dictionary<int, string> ReviewCommentPages { get; } = [];

    public HttpStatusCode BranchStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode PullRequestsStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode ChecksStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode PullRequestStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode ReviewsStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode ReviewCommentsStatusCode { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode DiffStatusCode { get; set; } = HttpStatusCode.OK;

    public Dictionary<string, string> ResponseHeaders { get; } = [];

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
        else if (path.EndsWith("/reviews", StringComparison.Ordinal))
        {
            status = ReviewsStatusCode;
            body = ReviewPages.Count == 0
                ? ReviewsJson
                : ReviewPages.GetValueOrDefault(PageOf(request.RequestUri.Query), "[]");
        }
        else if (path.EndsWith("/comments", StringComparison.Ordinal))
        {
            status = ReviewCommentsStatusCode;
            body = ReviewCommentPages.Count == 0
                ? ReviewCommentsJson
                : ReviewCommentPages.GetValueOrDefault(PageOf(request.RequestUri.Query), "[]");
        }
        else if (path.Contains("/pulls/", StringComparison.Ordinal))
        {
            if (request.Headers.Accept.Any(value => value.MediaType == "application/vnd.github.v3.diff"))
            {
                status = DiffStatusCode;
                body = Diff;
            }
            else
            {
                status = PullRequestStatusCode;
                body = PullRequestResponses.Count > 0
                    ? PullRequestResponses.Dequeue()
                    : PullRequestJson;
            }
        }
        else if (path.Contains("/pulls", StringComparison.Ordinal))
        {
            status = PullRequestsStatusCode;
            body = PullRequestsJson;
        }
        else if (path.Contains("/check-runs", StringComparison.Ordinal))
        {
            status = ChecksStatusCode;
            body = CheckRunsPages.Count == 0
                ? CheckRunsJson
                : CheckRunsPages.GetValueOrDefault(PageOf(request.RequestUri.Query), """{ "total_count": 0, "check_runs": [] }""");
        }

        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        foreach (var (name, value) in ResponseHeaders)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return Task.FromResult(response);
    }

    private static int PageOf(string query)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0
                && pair[..separator] == "page"
                && int.TryParse(pair[(separator + 1)..], out var page))
            {
                return page;
            }
        }

        return 1;
    }
}
