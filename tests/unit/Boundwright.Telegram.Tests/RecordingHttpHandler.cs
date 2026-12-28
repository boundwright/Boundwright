using System.Net;
using System.Text;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// Stands in for api.telegram.org or the Control Plane. It records the request URI, headers, and body so a
/// test can assert which host received which credential, and answers with a scripted response.
/// </summary>
public sealed class RecordingHttpHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> RequestUris { get; } = [];

    public List<string> RequestBodies { get; } = [];

    public Func<HttpRequestMessage, HttpResponseMessage> Response { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":[]}""", Encoding.UTF8, "application/json"),
        };

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);
        RequestUris.Add(request.RequestUri?.AbsoluteUri ?? string.Empty);
        if (request.Content is not null)
        {
            RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        }

        return Response(request);
    }
}
