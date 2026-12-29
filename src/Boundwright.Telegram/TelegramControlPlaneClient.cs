using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Boundwright.Shared;
using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram;

/// <summary>
/// The adapter's HTTP client for the Control Plane. Every transport or protocol failure becomes an outcome
/// the poller can act on, so a network fault never becomes a guess that an update was consumed. The
/// adapter's bearer token is presented here and to no other host
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0003](../../../docs/adr/0003-development-jwt-authentication.md)).
/// </summary>
public sealed class TelegramControlPlaneClient(
    HttpClient http,
    TelegramAdapterOptions options,
    ILogger<TelegramControlPlaneClient> logger) : ITelegramControlPlaneClient
{
    private readonly Uri _baseUrl = new(BaseUrl(options), UriKind.Absolute);
    private readonly string _token = Token(options);

    public async Task<TelegramLeaseOutcome> AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, "v1/telegram/poller/leases");
        request.Content = JsonContent.Create(new
        {
            botId = options.BotId,
            ownerId = options.PollerOwnerId,
        });

        return await SendLeaseAsync(request, cancellationToken);
    }

    public async Task<TelegramLeaseOutcome> RenewLeaseAsync(
        long generation,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Put,
            $"v1/telegram/poller/leases/{options.BotId}");
        request.Content = JsonContent.Create(new
        {
            botId = options.BotId,
            ownerId = options.PollerOwnerId,
            generation,
        });

        return await SendLeaseAsync(request, cancellationToken);
    }

    public async Task<TelegramLeaseOutcome> ReleaseLeaseAsync(
        long generation,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Delete,
            $"v1/telegram/poller/leases/{options.BotId}");
        request.Content = JsonContent.Create(new
        {
            botId = options.BotId,
            ownerId = options.PollerOwnerId,
            generation,
        });

        return await SendLeaseAsync(request, cancellationToken);
    }

    public async Task<TelegramOffsetOutcome> ReadOffsetAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            $"v1/telegram/poller/offsets/{options.BotId}");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Telegram offset read answered {StatusCode}.", (int)response.StatusCode);
                return new TelegramOffsetOutcome.Failed();
            }

            using var document = await ReadDocumentAsync(response, cancellationToken);
            return ReadOffset(document.RootElement);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the request URI; it is not logged.
            logger.LogWarning("Telegram offset read failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return new TelegramOffsetOutcome.Failed();
        }
    }

    public async Task<TelegramIntakeOutcome> SubmitAsync(
        TelegramIntakeSubmission submission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);

        using var request = CreateRequest(HttpMethod.Post, "v1/telegram/intake");
        request.Content = JsonContent.Create(new
        {
            botId = submission.BotId,
            senderNumericId = submission.SenderNumericId,
            chatId = submission.ChatId,
            updateId = submission.UpdateId,
            pollerGeneration = submission.PollerGeneration,
            messageId = submission.MessageId,
            text = submission.Text,
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                return await ReadCreatedAsync(response, cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return await ReadAcceptedAsync(response, cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                return new TelegramIntakeOutcome.StaleGeneration();
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                return new TelegramIntakeOutcome.InvalidBot();
            }

            logger.LogWarning("Telegram intake answered {StatusCode}.", (int)response.StatusCode);
            return new TelegramIntakeOutcome.Unavailable();
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the request URI; it is not logged.
            logger.LogWarning("Telegram intake failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return new TelegramIntakeOutcome.Unavailable();
        }
    }

    public async Task<TelegramNotificationOutcome> ReadNotificationsAsync(
        long botId,
        string ownerId,
        int max,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);

        var path = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"v1/telegram/notifications/{botId}?ownerId={Uri.EscapeDataString(ownerId)}&max={max}");
        using var request = CreateRequest(HttpMethod.Get, path);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning(
                    "Telegram notification read answered {StatusCode}.",
                    (int)response.StatusCode);
                return new TelegramNotificationOutcome.Failed();
            }

            using var document = await ReadDocumentAsync(response, cancellationToken);
            return ReadNotifications(document.RootElement);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the request URI; it is not logged.
            logger.LogWarning("Telegram notification read failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return new TelegramNotificationOutcome.Failed();
        }
    }

    public async Task<TelegramNotificationReportOutcome> ReportNotificationAsync(
        long notificationId,
        TelegramNotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        using var request = CreateRequest(
            HttpMethod.Post,
            $"v1/telegram/notifications/{notificationId}/deliveries");
        request.Content = JsonContent.Create(new
        {
            botId = delivery.BotId,
            ownerId = delivery.OwnerId,
            sent = delivery.Sent,
            reason = delivery.Reason,
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return TelegramNotificationReportOutcome.Accepted;
            }

            logger.LogWarning(
                "Telegram notification report answered {StatusCode}.",
                (int)response.StatusCode);
            return TelegramNotificationReportOutcome.Refused;
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the request URI; it is not logged.
            logger.LogWarning("Telegram notification report failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return TelegramNotificationReportOutcome.Refused;
        }
    }

    private async Task<TelegramLeaseOutcome> SendLeaseAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return await ReadGrantedAsync(response, cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                return new TelegramLeaseOutcome.Refused();
            }

            logger.LogWarning("Telegram poller lease answered {StatusCode}.", (int)response.StatusCode);
            return new TelegramLeaseOutcome.Unavailable();
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
#pragma warning disable S6667 // The exception message can carry the request URI; it is not logged.
            logger.LogWarning("Telegram poller lease failed with {ErrorType}.", ex.GetType().Name);
#pragma warning restore S6667
            return new TelegramLeaseOutcome.Unavailable();
        }
    }

    /// <summary>
    /// The Control Plane's stored offset, or <see cref="TelegramOffsetOutcome.Failed"/> when the body does not
    /// answer the question. An absent or null <c>nextOffset</c> is "no row yet"; any other value that is not a
    /// number, and a body that is not a JSON object at all, is refused rather than read as no offset
    /// (SPEC §16.3).
    /// </summary>
    private static TelegramOffsetOutcome ReadOffset(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new TelegramOffsetOutcome.Failed();
        }

        if (!root.TryGetProperty("nextOffset", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return new TelegramOffsetOutcome.Read(null);
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var offset))
        {
            return new TelegramOffsetOutcome.Read(offset);
        }

        return new TelegramOffsetOutcome.Failed();
    }

    private async Task<TelegramIntakeOutcome> ReadCreatedAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var document = await ReadDocumentAsync(response, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            logger.LogWarning("Telegram intake returned a creation that is not a JSON object.");
            return new TelegramIntakeOutcome.Unavailable();
        }

        if (TryReadLong(root, "taskId") is { } taskId
            && TryReadString(root, "state") is { } state
            && TryReadLong(root, "nextOffset") is { } nextOffset)
        {
            return new TelegramIntakeOutcome.Created(taskId, state, nextOffset);
        }

        logger.LogWarning("Telegram intake returned a creation without its task, state, or offset.");
        return new TelegramIntakeOutcome.Unavailable();
    }

    private async Task<TelegramIntakeOutcome> ReadAcceptedAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var document = await ReadDocumentAsync(response, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            logger.LogWarning("Telegram intake returned an acceptance that is not a JSON object.");
            return new TelegramIntakeOutcome.Unavailable();
        }

        if (TryReadLong(root, "nextOffset") is not { } nextOffset)
        {
            logger.LogWarning("Telegram intake returned an acceptance without an offset.");
            return new TelegramIntakeOutcome.Unavailable();
        }

        if (root.TryGetProperty("replay", out var replay) && replay.ValueKind == JsonValueKind.True)
        {
            return TryReadLong(root, "taskId") is { } taskId
                ? new TelegramIntakeOutcome.Replay(taskId, nextOffset)
                : new TelegramIntakeOutcome.Unavailable();
        }

        if (root.TryGetProperty("terminal", out var terminal) && terminal.ValueKind == JsonValueKind.True)
        {
            return new TelegramIntakeOutcome.Terminal(nextOffset);
        }

        logger.LogWarning("Telegram intake returned an acceptance with no replay or terminal marker.");
        return new TelegramIntakeOutcome.Unavailable();
    }

    private async Task<TelegramLeaseOutcome> ReadGrantedAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var document = await ReadDocumentAsync(response, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            logger.LogWarning("Telegram poller lease returned a grant that is not a JSON object.");
            return new TelegramLeaseOutcome.Unavailable();
        }

        if (TryReadLong(root, "generation") is { } generation
            && root.TryGetProperty("expiresAt", out var expiresAt)
            && expiresAt.ValueKind == JsonValueKind.String
            && expiresAt.TryGetDateTimeOffset(out var expiry))
        {
            return new TelegramLeaseOutcome.Granted(generation, expiry);
        }

        logger.LogWarning("Telegram poller lease returned a grant without its generation or expiry.");
        return new TelegramLeaseOutcome.Unavailable();
    }

    /// <summary>
    /// The claimed notifications of one read. A body that is not the expected object, or an entry without its
    /// id, chat, or message, is refused rather than read as an empty batch (SPEC §16.3).
    /// </summary>
    private static TelegramNotificationOutcome ReadNotifications(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("notifications", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return new TelegramNotificationOutcome.Failed();
        }

        var notifications = new List<TelegramPendingNotification>(list.GetArrayLength());
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || TryReadLong(entry, "notificationId") is not { } notificationId
                || TryReadLong(entry, "chatId") is not { } chatId
                || TryReadString(entry, "message") is not { } message)
            {
                return new TelegramNotificationOutcome.Failed();
            }

            notifications.Add(new TelegramPendingNotification(notificationId, chatId, message));
        }

        return new TelegramNotificationOutcome.Read(notifications);
    }

    private static async Task<JsonDocument> ReadDocumentAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(json);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }

    private static long? TryReadLong(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    private static string? TryReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string BaseUrl(TelegramAdapterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ControlPlaneBaseUrl))
        {
            throw new InvalidOperationException(
                "Telegram:ControlPlaneBaseUrl is required before the Control Plane client can be created.");
        }

        return EndpointUrl.Resolve(options.ControlPlaneBaseUrl, "/").AbsoluteUri;
    }

    private static string Token(TelegramAdapterOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ControlPlaneToken))
        {
            throw new InvalidOperationException(
                "Telegram:ControlPlaneToken is required before the Control Plane client can be created.");
        }

        return options.ControlPlaneToken;
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or TaskCanceledException or IOException or JsonException
        && !cancellationToken.IsCancellationRequested;
}
