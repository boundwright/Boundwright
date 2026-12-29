using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The notification drain: every claimed message is sent to the chat the Control Plane named and the Bot API's
/// answer is reported against its durable row. A refused send is recorded with a reason and does not stop the
/// batch, and a failed read sends nothing. SPEC §16.10, ADR-0055.
/// </summary>
public sealed class TelegramNotificationProcessorTests
{
    private static TelegramAdapterOptions Options() => new()
    {
        BotId = 123456,
        BotToken = "123456:bot-token",
        ControlPlaneBaseUrl = "http://control-plane.test",
        ControlPlaneToken = "control-plane-token",
        PollerOwnerId = "poller-a",
    };

    private static TelegramNotificationProcessor Create(
        FakeTelegramControlPlaneClient controlPlane,
        FakeTelegramBotClient bot) =>
        new(
            controlPlane,
            bot,
            Options(),
            NullLogger<TelegramNotificationProcessor>.Instance);

    [Fact]
    public async Task A_claimed_notification_is_sent_once_and_reported_as_sent()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(
            new TelegramNotificationOutcome.Read(
            [
                new TelegramPendingNotification(11, -100, "Task 42 reached consensus: repo pull request #7 at abc."),
            ]));
        var bot = new FakeTelegramBotClient();

        var delivered = await Create(controlPlane, bot).DeliverAsync(CancellationToken.None);

        Assert.Equal(1, delivered);
        Assert.Equal([(-100L, "Task 42 reached consensus: repo pull request #7 at abc.")], bot.Replies);
        var report = Assert.Single(controlPlane.NotificationReports);
        Assert.Equal(11, report.NotificationId);
        Assert.True(report.Delivery.Sent);
        Assert.Null(report.Delivery.Reason);
    }

    [Fact]
    public async Task A_refused_send_is_reported_with_a_reason_and_the_batch_continues()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(
            new TelegramNotificationOutcome.Read(
            [
                new TelegramPendingNotification(11, -100, "first"),
                new TelegramPendingNotification(12, -100, "second"),
            ]));
        var bot = new FakeTelegramBotClient { SendSucceeds = false };

        var delivered = await Create(controlPlane, bot).DeliverAsync(CancellationToken.None);

        Assert.Equal(0, delivered);
        Assert.Equal(2, controlPlane.NotificationReports.Count);
        Assert.All(controlPlane.NotificationReports, report =>
        {
            Assert.False(report.Delivery.Sent);
            Assert.Equal(TelegramNotificationProcessor.SendRefusedReason, report.Delivery.Reason);
        });
        Assert.Equal(2, bot.Replies.Count);
    }

    [Fact]
    public async Task A_failed_read_sends_nothing()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(new TelegramNotificationOutcome.Failed());
        var bot = new FakeTelegramBotClient();

        var delivered = await Create(controlPlane, bot).DeliverAsync(CancellationToken.None);

        Assert.Equal(0, delivered);
        Assert.Empty(bot.Replies);
        Assert.Empty(controlPlane.NotificationReports);
    }

    [Fact]
    public async Task Nothing_claimed_sends_nothing()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(
            new TelegramNotificationOutcome.Read([]));
        var bot = new FakeTelegramBotClient();

        var delivered = await Create(controlPlane, bot).DeliverAsync(CancellationToken.None);

        Assert.Equal(0, delivered);
        Assert.Empty(bot.Replies);
        Assert.Empty(controlPlane.NotificationReports);
    }

    [Fact]
    public async Task A_thrown_send_failure_is_reported_and_does_not_escape_the_drain()
    {
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(
            new TelegramNotificationOutcome.Read(
            [
                new TelegramPendingNotification(11, -100, "first"),
            ]));
        var bot = new FakeTelegramBotClient { SendThrows = new HttpRequestException("connection reset") };

        var delivered = await Create(controlPlane, bot).DeliverAsync(CancellationToken.None);

        Assert.Equal(0, delivered);
        var report = Assert.Single(controlPlane.NotificationReports);
        Assert.False(report.Delivery.Sent);
        Assert.Equal(TelegramNotificationProcessor.SendFailedReason, report.Delivery.Reason);
    }
}
