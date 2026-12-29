using System.Text.Json;

namespace Boundwright.Telegram;

/// <summary>
/// Parses a Bot API <c>getUpdates</c> response into the coordinates intake accepts. It is deliberately
/// tolerant of an update that is not a message: the update id is still returned so the durable offset can
/// advance past it, while its absent or non-message body becomes an unsupported message with no text.
/// A response that is not <c>ok</c> with a <c>result</c> array is a failed poll, not an empty batch.
/// </summary>
public static class TelegramUpdateParser
{
    public static bool TryParseUpdates(
        string? json,
        out IReadOnlyList<TelegramIncomingUpdate> updates,
        out string? problem)
    {
        updates = [];
        problem = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            problem = "the response body was empty";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ok", out var ok)
                || ok.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Array)
            {
                problem = "the response did not carry an ok result array";
                return false;
            }

            var parsed = new List<TelegramIncomingUpdate>();
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && TryReadLong(item, "update_id") is { } updateId)
                {
                    parsed.Add(ParseUpdate(item, updateId));
                }
            }

            updates = parsed;
            return true;
        }
        catch (JsonException)
        {
            problem = "the response body was not JSON";
            return false;
        }
    }

    private static TelegramIncomingUpdate ParseUpdate(JsonElement item, long updateId)
    {
        if (!item.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return new TelegramIncomingUpdate(updateId, null, null, null, null, false);
        }

        var forwarded = IsForwarded(message);
        var messageId = TryReadLong(message, "message_id");
        var chatId = message.TryGetProperty("chat", out var chat) && chat.ValueKind == JsonValueKind.Object
            ? TryReadLong(chat, "id")
            : null;
        var senderId = message.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object
            ? TryReadLong(from, "id")
            : null;

        // A message with no chat, sender, or message id cannot be attributed to anyone. Intake would see
        // an unsupported message anyway, so reading its text would only widen the untrusted input the
        // adapter holds. SPEC §11.4.
        var coordinatesComplete = chatId is not null && senderId is not null && messageId is not null;
        var text = !forwarded
            && coordinatesComplete
            && message.TryGetProperty("text", out var textElement)
            && textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString()
                : null;

        return new TelegramIncomingUpdate(updateId, chatId, senderId, messageId, text, forwarded);
    }

    private static bool IsForwarded(JsonElement message) =>
        message.TryGetProperty("forward_origin", out _)
        || message.TryGetProperty("forward_from", out _)
        || message.TryGetProperty("forward_from_chat", out _)
        || message.TryGetProperty("forward_date", out _)
        || message.TryGetProperty("forward_sender_name", out _);

    private static long? TryReadLong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;
    }
}
