using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The poller's decisions: a refused lease never calls Telegram, a terminal update advances the offset, a
/// retryable answer leaves it where it was, and a failed poll backs off instead of spinning. The fake Bot API
/// and Control Plane keep this test free of a network and a database
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </summary>
public sealed class TelegramPollerTests
{
    private static TelegramAdapterOptions Options(TimeSpan? backoff = null) => new()
    {
        BotId = 123456,
        BotToken = "123456:bot-token",
        ControlPlaneBaseUrl = "http://control-plane.test",
        ControlPlaneToken = "control-plane-token",
        ErrorBackoff = backoff ?? TimeSpan.FromMilliseconds(250),
    };

    private static TelegramPoller Create(
        FakeTelegramControlPlaneClient controlPlane,
        FakeTelegramBotClient bot,
        TimeProvider timeProvider,
        TimeSpan? backoff = null) =>
        new(
            bot,
            controlPlane,
            new TelegramIntakeProcessor(
                controlPlane,
                bot,
                Options(backoff),
                NullLogger<TelegramIntakeProcessor>.Instance),
            new TelegramNotificationProcessor(
                controlPlane,
                bot,
                Options(backoff),
                NullLogger<TelegramNotificationProcessor>.Instance),
            Options(backoff),
            timeProvider,
            NullLogger<TelegramPoller>.Instance);

    private static TelegramIncomingUpdate Update(long updateId = 41) =>
        new(updateId, -100, 12345, 9, "/implement boundwright #42", false);

    [Fact]
    public async Task A_refused_lease_polls_nothing()
    {
        var controlPlane = new FakeTelegramControlPlaneClient
        {
            Acquire = new TelegramLeaseOutcome.Refused(),
        };
        var bot = new FakeTelegramBotClient();

        var outcome = await Create(controlPlane, bot, TimeProvider.System)
            .RunAsync(CancellationToken.None);

        Assert.Equal(TelegramPollerOutcome.LeaseRefused, outcome);
        Assert.Empty(bot.Offsets);
        Assert.Empty(controlPlane.Submissions);
    }

    [Fact]
    public async Task A_terminal_update_advances_the_offset_and_sends_one_reply()
    {
        using var cancellation = new CancellationTokenSource();
        var controlPlane = new FakeTelegramControlPlaneClient { Offset = 10 };
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Created(7, "Proposed", 42));
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 2,
            Cancellation = cancellation,
        };
        bot.Polls.Enqueue(new TelegramUpdatesResult.Received([Update()]));

        var outcome = await Create(controlPlane, bot, new ImmediateTimeProvider())
            .RunAsync(cancellation.Token);

        Assert.Equal(TelegramPollerOutcome.Stopped, outcome);
        Assert.Equal(new long?[] { 10, 42 }, bot.Offsets);
        Assert.Single(bot.Replies);
        Assert.Equal(1, controlPlane.ReleaseCalls);
    }

    [Fact]
    public async Task A_retryable_answer_leaves_the_offset_where_it_was()
    {
        using var cancellation = new CancellationTokenSource();
        var controlPlane = new FakeTelegramControlPlaneClient { Offset = 10 };
        controlPlane.Outcomes.Enqueue(new TelegramIntakeOutcome.Unavailable());
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 2,
            Cancellation = cancellation,
        };
        bot.Polls.Enqueue(new TelegramUpdatesResult.Received([Update()]));

        await Create(controlPlane, bot, new ImmediateTimeProvider())
            .RunAsync(cancellation.Token);

        Assert.Equal(new long?[] { 10, 10 }, bot.Offsets);
        Assert.Empty(bot.Replies);
    }

    [Fact]
    public async Task A_failed_poll_backs_off_before_polling_again()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ImmediateTimeProvider();
        var controlPlane = new FakeTelegramControlPlaneClient { Offset = 10 };
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 2,
            Cancellation = cancellation,
        };
        bot.Polls.Enqueue(new TelegramUpdatesResult.Failed());

        await Create(controlPlane, bot, clock, TimeSpan.FromMilliseconds(250))
            .RunAsync(cancellation.Token);

        Assert.Equal(2, bot.Offsets.Count);
        Assert.Contains(TimeSpan.FromMilliseconds(250), clock.Delays);
    }

    [Fact]
    public async Task An_unavailable_renewal_backs_off_before_polling()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ImmediateTimeProvider();
        var controlPlane = new FakeTelegramControlPlaneClient { Offset = 10 };
        controlPlane.Renewals.Enqueue(new TelegramLeaseOutcome.Unavailable());
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 1,
            Cancellation = cancellation,
        };

        await Create(controlPlane, bot, clock, TimeSpan.FromMilliseconds(250))
            .RunAsync(cancellation.Token);

        Assert.Single(bot.Offsets);
        Assert.Contains(TimeSpan.FromMilliseconds(250), clock.Delays);
    }

    [Fact]
    public async Task An_unreadable_offset_backs_off_before_the_first_poll_rather_than_polling_with_none()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ImmediateTimeProvider();
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.OffsetAnswers.Enqueue(new TelegramOffsetOutcome.Failed());
        controlPlane.OffsetAnswers.Enqueue(new TelegramOffsetOutcome.Read(10));
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 1,
            Cancellation = cancellation,
        };

        await Create(controlPlane, bot, clock, TimeSpan.FromMilliseconds(250))
            .RunAsync(cancellation.Token);

        Assert.Equal(2, controlPlane.OffsetReads);
        Assert.Contains(TimeSpan.FromMilliseconds(250), clock.Delays);
        Assert.Equal(new long?[] { 10 }, bot.Offsets);
    }

    [Fact]
    public async Task A_pending_consensus_notification_is_delivered_during_a_poll_cycle()
    {
        using var cancellation = new CancellationTokenSource();
        var controlPlane = new FakeTelegramControlPlaneClient();
        controlPlane.NotificationAnswers.Enqueue(
            new TelegramNotificationOutcome.Read(
            [
                new TelegramPendingNotification(11, -100, "Task 42 reached consensus."),
            ]));
        var bot = new FakeTelegramBotClient
        {
            StopAfterPolls = 2,
            Cancellation = cancellation,
        };

        await Create(controlPlane, bot, TimeProvider.System)
            .RunAsync(cancellation.Token);

        Assert.Equal([(-100L, "Task 42 reached consensus.")], bot.Replies);
        Assert.Single(controlPlane.NotificationReports);
        Assert.True(controlPlane.NotificationReports[0].Delivery.Sent);
    }

    [Fact]
    public async Task A_lost_lease_stops_before_the_next_poll()
    {
        var controlPlane = new FakeTelegramControlPlaneClient
        {
            Renew = new TelegramLeaseOutcome.Refused(),
        };
        var bot = new FakeTelegramBotClient();

        var outcome = await Create(controlPlane, bot, TimeProvider.System)
            .RunAsync(CancellationToken.None);

        Assert.Equal(TelegramPollerOutcome.LeaseLost, outcome);
        Assert.Empty(bot.Offsets);
    }
}
