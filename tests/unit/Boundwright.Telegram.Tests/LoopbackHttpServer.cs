using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// A one-response HTTP server on loopback, so a test can drive the host's real <see cref="HttpClientHandler"/>
/// instead of substituting a handler that has no redirect policy of its own. It records the request line of
/// every request it answers, which is where a Bot API token in the path would appear.
/// </summary>
public sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _rawResponse;
    private readonly List<string> _requestLines = [];
    private readonly Task _accepting;

    private LoopbackHttpServer(string rawResponse)
    {
        _rawResponse = rawResponse;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _accepting = Task.Run(AcceptAsync, CancellationToken.None);
    }

    public Uri BaseAddress => new($"http://127.0.0.1:{Port}/", UriKind.Absolute);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<string> RequestLines
    {
        get
        {
            lock (_requestLines)
            {
                return [.. _requestLines];
            }
        }
    }

    /// <summary>A server that answers every request with <paramref name="rawResponse"/> verbatim.</summary>
    public static LoopbackHttpServer Answering(string rawResponse)
    {
        ArgumentNullException.ThrowIfNull(rawResponse);
        return new LoopbackHttpServer(rawResponse);
    }

    /// <summary>A server that answers <c>200</c> with a Bot API <c>ok</c> body and no updates.</summary>
    public static LoopbackHttpServer AnsweringOk() => Answering(BotApiOk());

    /// <summary>A server that answers a <c>302</c> to <paramref name="location"/> and nothing else.</summary>
    public static LoopbackHttpServer RedirectingTo(Uri location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return Answering(
            $"HTTP/1.1 302 Found\r\nLocation: {location.AbsoluteUri}\r\nContent-Length: 0\r\n"
            + "Connection: close\r\n\r\n");
    }

    public static string BotApiOk() => RawHttpResponse("""{"ok":true,"result":[]}""");

    public static string RawHttpResponse(string json) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\n"
        + $"Connection: close\r\n\r\n{json}";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (SocketException)
        {
            // The listener was stopped while accepting, which is how this server ends.
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            await ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var requestLine = await ReadRequestAsync(stream, _stop.Token);
            lock (_requestLines)
            {
                _requestLines.Add(requestLine);
            }

            var response = Encoding.ASCII.GetBytes(_rawResponse);
            await stream.WriteAsync(response, _stop.Token);
        }
    }

    /// <summary>Reads one request head (and its declared body) and returns its request line.</summary>
    private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var head = new StringBuilder();
        var buffer = new byte[1024];
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        var text = head.ToString();
        var contentLength = 0;
        foreach (var line in text.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                _ = int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
            }
        }

        var bodyRead = text.Length - (text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);
        while (bodyRead < contentLength)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            bodyRead += read;
        }

        var lineBreak = text.IndexOf("\r\n", StringComparison.Ordinal);
        return lineBreak < 0 ? text : text[..lineBreak];
    }
}
