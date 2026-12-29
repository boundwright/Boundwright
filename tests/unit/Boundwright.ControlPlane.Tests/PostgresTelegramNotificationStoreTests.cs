using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Persistence;
using Boundwright.ControlPlane.Telegram;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The outbound-notification queue against real PostgreSQL: a claim belongs to one owner, a lapsed claim is
/// reclaimable, a sent row is never rewritten by a late report, a failed attempt is recorded with its reason
/// and retried, and the attempt bound abandons the row. SPEC §16.10, ADR-0055.
/// </summary>
public sealed class PostgresTelegramNotificationStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const long BotId = 123456;
    private const long ChatId = -100;
    private const string Owner = "poller-a";

    private long _taskId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        _taskId = await TestTasks.SeedAsync(db, projectId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_claim_hands_a_pending_row_to_one_owner_and_not_to_a_second()
    {
        await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));

        var first = await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None);
        var second = await store.ClaimAsync(BotId, "poller-b", 10, CancellationToken.None);

        var claimed = Assert.Single(first);
        Assert.Equal(_taskId, claimed.TaskId);
        Assert.Equal(ChatId, claimed.ChatId);
        Assert.Equal(TelegramNotificationState.Pending, claimed.State);
        Assert.Empty(second);
    }

    [Fact]
    public async Task A_claim_of_another_bot_hands_nothing()
    {
        await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));

        var claimed = await store.ClaimAsync(BotId + 1, Owner, 10, CancellationToken.None);

        Assert.Empty(claimed);
    }

    [Fact]
    public async Task A_lapsed_claim_is_reclaimable_by_time()
    {
        await SeedNotificationAsync();

        var clock = new MutableTimeProvider(Now);
        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, clock);

        Assert.Single(await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None));

        clock.Advance(PostgresTelegramNotificationStore.ClaimWindow + TimeSpan.FromSeconds(1));
        var reclaimed = await store.ClaimAsync(BotId, "poller-b", 10, CancellationToken.None);

        Assert.Single(reclaimed);
    }

    [Fact]
    public async Task A_sent_report_marks_the_row_and_a_repeat_report_changes_nothing()
    {
        var notificationId = await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));
        await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None);

        var first = await store.ReportAsync(
            notificationId,
            new TelegramNotificationDeliveryRequest(BotId, Owner, Sent: true, Reason: null),
            CancellationToken.None);

        Assert.Equal(TelegramNotificationDeliveryOutcome.Accepted, first);

        // A late failure for the same row must not overwrite a confirmed send.
        var repeat = await store.ReportAsync(
            notificationId,
            new TelegramNotificationDeliveryRequest(BotId, Owner, Sent: false, Reason: "BotApiRefused"),
            CancellationToken.None);

        Assert.Equal(TelegramNotificationDeliveryOutcome.Accepted, repeat);

        var row = await db.TelegramNotifications.AsNoTracking().SingleAsync(n => n.NotificationId == notificationId);
        Assert.Equal(nameof(TelegramNotificationState.Sent), row.State);
        Assert.Equal(1, row.Attempts);
        Assert.Null(row.LastError);
        Assert.Equal(Now, row.SentAt);
        Assert.Null(row.ClaimOwner);
    }

    [Fact]
    public async Task A_failed_report_records_the_reason_and_hands_the_row_back_for_retry()
    {
        var notificationId = await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));
        await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None);

        await store.ReportAsync(
            notificationId,
            new TelegramNotificationDeliveryRequest(BotId, Owner, Sent: false, Reason: "BotApiRefused"),
            CancellationToken.None);

        var row = await db.TelegramNotifications.AsNoTracking().SingleAsync(n => n.NotificationId == notificationId);
        Assert.Equal(nameof(TelegramNotificationState.Pending), row.State);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("BotApiRefused", row.LastError);
        Assert.Null(row.SentAt);

        // The claim was released, so the retry does not wait for the claim window to lapse.
        var retried = await store.ClaimAsync(BotId, "poller-b", 10, CancellationToken.None);
        Assert.Single(retried);
    }

    [Fact]
    public async Task A_row_is_abandoned_at_the_attempt_bound_with_its_last_reason()
    {
        var notificationId = await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));

        for (var attempt = 1; attempt <= PostgresTelegramNotificationStore.MaxDeliveryAttempts; attempt++)
        {
            var claimed = await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None);
            var notification = Assert.Single(claimed);
            Assert.Equal(notificationId, notification.NotificationId);
            await store.ReportAsync(
                notificationId,
                new TelegramNotificationDeliveryRequest(BotId, Owner, Sent: false, Reason: "BotApiRefused"),
                CancellationToken.None);
        }

        var row = await db.TelegramNotifications.AsNoTracking().SingleAsync(n => n.NotificationId == notificationId);
        Assert.Equal(nameof(TelegramNotificationState.Failed), row.State);
        Assert.Equal(PostgresTelegramNotificationStore.MaxDeliveryAttempts, row.Attempts);
        Assert.Equal("BotApiRefused", row.LastError);
        Assert.Empty(await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None));
    }

    [Fact]
    public async Task A_report_from_an_owner_that_does_not_hold_the_row_is_refused()
    {
        var notificationId = await SeedNotificationAsync();

        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));
        await store.ClaimAsync(BotId, Owner, 10, CancellationToken.None);

        var outcome = await store.ReportAsync(
            notificationId,
            new TelegramNotificationDeliveryRequest(BotId, "poller-b", Sent: true, Reason: null),
            CancellationToken.None);

        Assert.Equal(TelegramNotificationDeliveryOutcome.NotClaimed, outcome);
        var row = await db.TelegramNotifications.AsNoTracking().SingleAsync(n => n.NotificationId == notificationId);
        Assert.Equal(nameof(TelegramNotificationState.Pending), row.State);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public async Task A_report_for_an_unknown_row_is_unknown()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var store = new PostgresTelegramNotificationStore(db, new MutableTimeProvider(Now));

        var outcome = await store.ReportAsync(
            long.MaxValue,
            new TelegramNotificationDeliveryRequest(BotId, Owner, Sent: true, Reason: null),
            CancellationToken.None);

        Assert.Equal(TelegramNotificationDeliveryOutcome.Unknown, outcome);
    }

    [Fact]
    public async Task A_notification_naming_a_revision_that_does_not_exist_is_refused()
    {
        await using var db = await fixture.CreateDbContextAsync();
        db.TelegramNotifications.Add(new TelegramNotificationRecord
        {
            BotId = BotId,
            ChatId = ChatId,
            TaskId = _taskId,
            RequirementsRevision = 99,
            Round = 1,
            PullRequestNumber = 7,
            HeadSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Message = "Task 1 reached consensus.",
            State = nameof(TelegramNotificationState.Pending),
            Attempts = 0,
            CreatedAt = Now,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private async Task<long> SeedNotificationAsync()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var row = new TelegramNotificationRecord
        {
            BotId = BotId,
            ChatId = ChatId,
            TaskId = _taskId,
            RequirementsRevision = 1,
            Round = 1,
            PullRequestNumber = 7,
            HeadSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Message = "Task 1 reached consensus.",
            State = nameof(TelegramNotificationState.Pending),
            Attempts = 0,
            CreatedAt = Now,
        };

        db.TelegramNotifications.Add(row);
        await db.SaveChangesAsync();
        return row.NotificationId;
    }
}
