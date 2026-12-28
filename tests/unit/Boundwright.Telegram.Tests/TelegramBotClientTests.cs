using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The Bot API client sends the token in the configured base URL's path and nowhere else, and a transport
/// failure never puts the token in a log line. The fake handler stands in for api.telegram.org, so no live
/// token is needed ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public sealed class TelegramBotClientTests
{
    private const string Token = "123456:super-secret-bot-token";

    private static TelegramAdapterOptions Options() => new()
    {
        BotId = 123456,
        BotToken = Token,
        ApiBaseUrl = "https://api.telegram.test",
    };

    [Fact]
    public async Task GetUpdates_presents_the_token_only_in_the_configured_host_s_path()
    {
        var handler = new RecordingHttpHandler();
        using var http = new HttpClient(handler);
        var client = new TelegramBotClient(http, Options(), NullLogger<TelegramBotClient>.Instance);

        var result = await client.GetUpdatesAsync(17, CancellationToken.None);

        Assert.IsType<TelegramUpdatesResult.Received>(result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("api.telegram.test", request.RequestUri?.Host);
        Assert.Equal("https", request.RequestUri?.Scheme);
        Assert.Contains("/bot", request.RequestUri?.PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("getUpdates", request.RequestUri?.PathAndQuery, StringComparison.Ordinal);
        Assert.Null(request.Headers.Authorization);

        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(17, body.RootElement.GetProperty("offset").GetInt64());
        Assert.Equal(30, body.RootElement.GetProperty("timeout").GetInt64());
    }

    [Fact]
    public async Task SendMessage_reports_success_only_for_an_ok_body()
    {
        var handler = new RecordingHttpHandler
        {
            Response = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":false,"description":"chat not found"}"""),
            },
        };
        using var http = new HttpClient(handler);
        var client = new TelegramBotClient(http, Options(), NullLogger<TelegramBotClient>.Instance);

        Assert.False(await client.SendMessageAsync(-100, "Task 7 created (Proposed).", CancellationToken.None));

        handler.Response = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":5}}"""),
        };
        Assert.True(await client.SendMessageAsync(-100, "Task 7 created (Proposed).", CancellationToken.None));
    }

    [Fact]
    public async Task A_transport_failure_never_logs_the_token()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var handler = new RecordingHttpHandler
        {
            // The request URI carries the token, so logging the exception's message would leak it.
            Response = request => throw new HttpRequestException($"failed for {request.RequestUri}"),
        };
        using var http = new HttpClient(handler);
        var client = new TelegramBotClient(
            http,
            Options(),
            factory.CreateLogger<TelegramBotClient>());

        var result = await client.GetUpdatesAsync(17, CancellationToken.None);

        Assert.IsType<TelegramUpdatesResult.Failed>(result);
        Assert.NotEmpty(logs.Messages);
        Assert.DoesNotContain(logs.Messages, line => line.Contains(Token, StringComparison.Ordinal));
    }
}
