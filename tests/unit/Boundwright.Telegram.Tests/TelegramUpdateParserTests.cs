namespace Boundwright.Telegram.Tests;

/// <summary>
/// The parser is where forwarded text stops being read. It also keeps an update that is not a message as a
/// terminal id, so a malformed chat message advances the durable offset instead of wedging the poller
/// ([SPEC §11.4](../../../SPEC.md#114-message-trust), [SPEC §16.10](../../../SPEC.md#1610-telegram-and-ui)).
/// </summary>
public sealed class TelegramUpdateParserTests
{
    [Fact]
    public void A_message_carries_its_coordinates_and_text()
    {
        const string Json = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 41,
                  "message": {
                    "message_id": 9,
                    "from": { "id": 12345 },
                    "chat": { "id": -100 },
                    "text": "/implement boundwright #42"
                  }
                }
              ]
            }
            """;

        var parsed = TelegramUpdateParser.TryParseUpdates(Json, out var updates, out var problem);

        Assert.True(parsed);
        Assert.Null(problem);
        var update = Assert.Single(updates);
        Assert.Equal(41, update.UpdateId);
        Assert.Equal(9, update.MessageId);
        Assert.Equal(12345, update.SenderNumericId);
        Assert.Equal(-100, update.ChatId);
        Assert.Equal("/implement boundwright #42", update.Text);
        Assert.False(update.IsForwarded);
    }

    [Fact]
    public void A_forwarded_message_keeps_its_id_but_its_text_is_never_read()
    {
        const string Json = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 42,
                  "message": {
                    "message_id": 10,
                    "from": { "id": 12345 },
                    "chat": { "id": -100 },
                    "text": "/implement boundwright #42",
                    "forward_origin": { "type": "user" }
                  }
                }
              ]
            }
            """;

        Assert.True(TelegramUpdateParser.TryParseUpdates(Json, out var updates, out _));

        var update = Assert.Single(updates);
        Assert.True(update.IsForwarded);
        Assert.Null(update.Text);
    }

    [Fact]
    public void An_update_that_is_not_a_message_is_terminal_with_no_text()
    {
        Assert.True(TelegramUpdateParser.TryParseUpdates(
            """{"ok":true,"result":[{"update_id":43,"edited_message":{"text":"ignored"}}]}""",
            out var updates,
            out _));

        var update = Assert.Single(updates);
        Assert.Equal(43, update.UpdateId);
        Assert.Null(update.Text);
        Assert.Null(update.ChatId);
        Assert.False(update.IsForwarded);
    }

    [Theory]
    [InlineData("""{"ok":false,"description":"Unauthorized"}""")]
    [InlineData("""{"ok":true}""")]
    [InlineData("not json")]
    [InlineData("")]
    public void A_response_that_is_not_an_ok_result_array_is_a_failed_poll(string json)
    {
        Assert.False(TelegramUpdateParser.TryParseUpdates(json, out var updates, out var problem));
        Assert.Empty(updates);
        Assert.NotNull(problem);
    }
}
