using System.Net.Http.Json;
using System.Text.Json;
using Boundwright.Shared;
using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram;

/// <summary>
/// The Bot API transport. The bot token travels only in the request path under
/// <see cref="TelegramAdapterOptions.ApiBaseUrl"/>; it is never an <c>Authorization</c> header, never a
/// query parameter, and never a log argument. Redirects are refused by the host's handler so a redirect
/// cannot present the token to a different host ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
/// <remarks>
/// A failed poll or reply is a closed result, never an exception that faults the loop. The exception's
/// message is not logged because some HTTP failures embed the request URI, and the URI carries the token.
/// </remarks>
public sealed class TelegramBotClient(
    HttpClient http,
    TelegramAdapterOptions options,
    ILogger<TelegramBotClient> logger) : ITelegramBotClient
{
    private readonly string _botToken = Token(options);

    public async Task<TelegramUpdatesResult> GetUpdatesAsync(
        long? offset,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["timeout"] = (long)options.PollTimeout.TotalSeconds,
            ["allowed_updates"] = new[] { "message" },
        };
        if (offset is { } value)
        {
            body["offset"] = value;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint("getUpdates"))
        {
            Content = JsonContent.Create(body),
        };

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Telegram getUpdates answered {StatusCode}.", (int)response.StatusCode);
                return new TelegramUpdatesResult.Failed();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!TelegramUpdateParser.TryParseUpdates(json, out var updates, out var problem))
            {
                logger.LogWarning("Telegram getUpdates body was not readable: {Problem}.", problem);
                return new TelegramUpdatesResult.Failed();
            }

            return new TelegramUpdatesResult.Received(updates);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the token-bearing request URI.
            logger.LogWarning("Telegram getUpdates failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return new TelegramUpdatesResult.Failed();
        }
    }

    public async Task<bool> SendMessageAsync(
        long chatId,
        string text,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint("sendMessage"))
        {
            Content = JsonContent.Create(new { chat_id = chatId, text }),
        };

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Telegram sendMessage answered {StatusCode}.", (int)response.StatusCode);
                return false;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return IsOk(json);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the token-bearing request URI.
            logger.LogWarning("Telegram sendMessage failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return false;
        }
    }

    private static string Token(TelegramAdapterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.BotToken))
        {
            throw new InvalidOperationException(
                "Telegram:BotToken is required before the Bot API client can be created.");
        }

        return options.BotToken;
    }

    private Uri Endpoint(string method) => EndpointUrl.Resolve(
        options.ApiBaseUrl,
        string.Concat(
            "bot",
            Uri.EscapeDataString(_botToken),
            Path.AltDirectorySeparatorChar,
            method));

    private static bool IsOk(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or TaskCanceledException or IOException
        && !cancellationToken.IsCancellationRequested;
}
