using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The processor sends a reply only for a creation, passes the text through opaquely, and drops a forwarded
/// message's text. The replay marker is the reason a Telegram retry produces no second task and no second
/// reply ([SPEC §11.4](../../../SPEC.md#114-message-trust), [ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public sealed class TelegramIntakeProcessorTests
{
    private const string BotToken = "123456:super-secret-bot-token";
    private const string ControlPlaneToken = "control-plane-secret";

    private static TelegramAdapterOptions Options() => new()
    {
        BotId = 123456,
        BotToken = BotToken,
        ControlPlaneToken = ControlPlaneToken,
    };

    private static TelegramIncomingUpdate Update(bool forwarded = false) =>
        new(41, -100, 12345, 9, "/implement boundwright #42", forwarded);

    private static TelegramIntakeProcessor Create(
        FakeTelegramControlPlaneClient controlPlane,
        FakeTelegramBotClient bot,
        ILogger<TelegramIntakeProcessor>? logger = null) =>
        new(controlPlane, bot, Options(), logger ?? NullLogger<TelegramIntakeProcessor>.Instance);

    [Fact]
    public async Task A_creation_is_replied_to_once_with_the_task_id_and_state()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Created(7, "Proposed", 42));
        var bot = new FakeTelegramBotClient();

        var result = await Create(controlPlane, bot).ProcessAsync(Update(), 3, CancellationToken.None);

        Assert.Equal(TelegramProcessStatus.Advanced, result.Status);
        Assert.Equal(42, result.NextOffset);
        Assert.True(result.Replied);
        var reply = Assert.Single(bot.Replies);
        Assert.Equal(-100, reply.ChatId);
        Assert.Contains("7", reply.Text, StringComparison.Ordinal);
        Assert.Contains("Proposed", reply.Text, StringComparison.Ordinal);

        // The reference is opaque: it reaches intake exactly as the sender wrote it, with no parsing here.
        var submission = Assert.Single(controlPlane.Submissions);
        Assert.Equal("/implement boundwright #42", submission.Text);
        Assert.Equal(3, submission.PollerGeneration);
        Assert.Equal(41, submission.UpdateId);
    }

    [Fact]
    public async Task A_replay_advances_the_offset_and_sends_no_reply()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Replay(7, 42));
        var bot = new FakeTelegramBotClient();

        var result = await Create(controlPlane, bot).ProcessAsync(Update(), 3, CancellationToken.None);

        Assert.Equal(TelegramProcessStatus.Advanced, result.Status);
        Assert.Equal(42, result.NextOffset);
        Assert.False(result.Replied);
        Assert.Empty(bot.Replies);
    }

    [Fact]
    public async Task An_unsupported_message_advances_the_offset_and_sends_no_reply()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Terminal(42));
        var bot = new FakeTelegramBotClient();

        var result = await Create(controlPlane, bot).ProcessAsync(
            new TelegramIncomingUpdate(41, -100, 12345, 9, "just some free text", false),
            3,
            CancellationToken.None);

        Assert.Equal(TelegramProcessStatus.Advanced, result.Status);
        Assert.Equal(42, result.NextOffset);
        Assert.False(result.Replied);
        Assert.Empty(bot.Replies);
    }

    [Fact]
    public async Task A_forwarded_message_s_text_is_not_submitted()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Terminal(42));
        var bot = new FakeTelegramBotClient();

        await Create(controlPlane, bot).ProcessAsync(Update(forwarded: true), 3, CancellationToken.None);

        var submission = Assert.Single(controlPlane.Submissions);
        Assert.Null(submission.Text);
        Assert.Empty(bot.Replies);
    }

    [Fact]
    public async Task A_failed_reply_leaves_the_task_created_and_is_logged_without_the_token()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Created(7, "Proposed", 42));
        var bot = new FakeTelegramBotClient { SendSucceeds = false };

        var result = await Create(
            controlPlane,
            bot,
            factory.CreateLogger<TelegramIntakeProcessor>()).ProcessAsync(Update(), 3, CancellationToken.None);

        Assert.Equal(TelegramProcessStatus.Advanced, result.Status);
        Assert.Equal(42, result.NextOffset);
        Assert.False(result.Replied);
        Assert.Contains(logs.Messages, line => line.Contains("could not be sent", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, line => line.Contains(BotToken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Neither_credential_reaches_a_log_line_a_reply_or_the_intake_body()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Created(7, "Proposed", 42));
        var bot = new FakeTelegramBotClient();

        await Create(
            controlPlane,
            bot,
            factory.CreateLogger<TelegramIntakeProcessor>()).ProcessAsync(Update(), 3, CancellationToken.None);

        var reply = Assert.Single(bot.Replies);
        var submission = Assert.Single(controlPlane.Submissions);
        Assert.DoesNotContain(BotToken, reply.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(ControlPlaneToken, reply.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(BotToken, submission.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Messages, line => line.Contains(BotToken, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, line => line.Contains(ControlPlaneToken, StringComparison.Ordinal));
    }
}
