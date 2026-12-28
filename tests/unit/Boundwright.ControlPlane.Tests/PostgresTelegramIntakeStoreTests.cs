using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Projects;
using Boundwright.ControlPlane.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskState = Boundwright.Contracts.Tasks.TaskState;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// Telegram intake's correctness claims are database claims: the unique delivery key, the refusal row,
/// the task/revision, and the fenced poller generation must all be observed against PostgreSQL.
/// ADR-0051, issue #97.
/// </summary>
public sealed class PostgresTelegramIntakeStoreTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long BotId = 123456;
    private const long ChatId = -100;
    private const long SenderNumericId = 12345;
    private const string ActorId = "telegram-intake-owner";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task One_update_creates_one_proposed_task_and_a_replay_returns_the_same_task()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var options = ValidOptions(project.ProjectId);
        var store = CreateStore(db, options);
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));

        var request = NewRequest(lease.Generation, 10, "/implement telegram fix this verbatim");
        var created = Assert.IsType<TelegramIntakeResult.Created>(
            await store.ProcessAsync(request, CancellationToken.None));
        var replay = Assert.IsType<TelegramIntakeResult.Replay>(
            await store.ProcessAsync(request, CancellationToken.None));

        Assert.Equal(created.TaskId, replay.TaskId);
        Assert.Equal(11, created.NextOffset);
        Assert.Equal(11, replay.NextOffset);
        Assert.Equal(1, await db.Tasks.CountAsync());
        Assert.Equal(1, await db.TelegramUpdates.CountAsync());

        var task = await db.Tasks.SingleAsync();
        var revision = await db.TaskRevisions.SingleAsync();
        Assert.Equal(task.TaskId, revision.TaskId);
        Assert.Equal(TaskState.Proposed, task.State);
        Assert.Equal("fix this verbatim", revision.Instruction);
        Assert.Equal("https://example.test/telegram", revision.RepositoryUrl);
        Assert.Equal("main", revision.Branch);
    }

    [Fact]
    public async Task An_unknown_sender_writes_one_sender_not_allowlisted_refusal_and_no_task()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var store = CreateStore(db, ValidOptions(project.ProjectId));
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));

        var result = await store.ProcessAsync(
            NewRequest(lease.Generation, 10, "/implement telegram stranger", senderNumericId: 99999),
            CancellationToken.None);

        var terminal = Assert.IsType<TelegramIntakeResult.Terminal>(result);
        Assert.Equal(TelegramRefusalReason.SenderNotAllowlisted, terminal.Reason);
        Assert.Equal(1, await db.TelegramRefusals.CountAsync());
        Assert.Equal(0, await db.Tasks.CountAsync());
        Assert.Equal(TelegramRefusalReason.SenderNotAllowlisted, (await db.TelegramRefusals.SingleAsync()).Reason);
    }

    [Fact]
    public async Task A_stale_generation_writes_no_update_task_or_offset()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var store = CreateStore(db, ValidOptions(project.ProjectId));
        var first = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));
        Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.ReleaseLeaseAsync(BotId, "poller-a", first.Generation, CancellationToken.None));
        Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-b", CancellationToken.None));

        var result = await store.ProcessAsync(
            NewRequest(first.Generation, 10, "/implement telegram stale"),
            CancellationToken.None);

        Assert.IsType<TelegramIntakeResult.StaleGeneration>(result);
        Assert.Equal(0, await db.TelegramUpdates.CountAsync());
        Assert.Equal(0, await db.TelegramPollerOffsets.CountAsync());
        Assert.Equal(0, await db.Tasks.CountAsync());
    }

    [Fact]
    public async Task A_sender_who_owns_another_project_gets_one_sender_does_not_own_project_refusal()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var source = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Source project"),
            CancellationToken.None);
        var target = await new PostgresProjectStore(db).CreateAsync(
            NewProject("another-owner", "Target project"),
            CancellationToken.None);
        var options = ValidOptions(target.ProjectId);
        var store = CreateStore(db, options);
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));

        var result = await store.ProcessAsync(
            NewRequest(lease.Generation, 10, "/implement telegram foreign"),
            CancellationToken.None);

        var terminal = Assert.IsType<TelegramIntakeResult.Terminal>(result);
        Assert.Equal(TelegramRefusalReason.SenderDoesNotOwnProject, terminal.Reason);
        Assert.Equal(1, await db.TelegramRefusals.CountAsync());
        Assert.Equal(0, await db.Tasks.CountAsync());
        Assert.NotEqual(source.ProjectId, target.ProjectId);
    }

    [Fact]
    public async Task An_unsupported_message_writes_no_update_row_but_advances_the_observed_offset()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var store = CreateStore(db, ValidOptions(1));
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));

        var result = Assert.IsType<TelegramIntakeResult.Terminal>(
            await store.ProcessAsync(NewRequest(lease.Generation, 10, "hello"), CancellationToken.None));

        Assert.Equal(11, result.NextOffset);
        Assert.Equal(0, await db.TelegramUpdates.CountAsync());
        Assert.Equal(11, await store.GetOffsetAsync(BotId, CancellationToken.None));
    }

    [Fact]
    public async Task A_gap_between_observed_terminal_updates_does_not_wedge_the_offset()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var store = CreateStore(db, ValidOptions(project.ProjectId));
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));

        await store.ProcessAsync(
            NewRequest(lease.Generation, 10, "/implement telegram first"),
            CancellationToken.None);
        var second = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 12, "/implement telegram second"),
            CancellationToken.None));

        Assert.Equal(13, second.NextOffset);
        Assert.Equal(13, await store.GetOffsetAsync(BotId, CancellationToken.None));
    }

    [Fact]
    public async Task A_retryable_update_blocks_a_higher_terminal_update_until_it_is_retried()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var options = ValidOptions(project.ProjectId);
        var store = CreateStore(db, options);
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));
        var unavailableStore = CreateStore(db, options, new UnavailableAuthorization());

        Assert.IsType<TelegramIntakeResult.Unavailable>(await unavailableStore.ProcessAsync(
            NewRequest(lease.Generation, 11, "/implement telegram retry"),
            CancellationToken.None));
        Assert.Equal(11, await store.GetOffsetAsync(BotId, CancellationToken.None));

        var higher = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 12, "/implement telegram higher"),
            CancellationToken.None));
        Assert.Equal(11, higher.NextOffset);

        var retried = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 11, "/implement telegram retry"),
            CancellationToken.None));
        Assert.Equal(13, retried.NextOffset);
        Assert.Equal(2, await db.Tasks.CountAsync());
    }

    [Fact]
    public async Task Multiple_retryable_updates_are_durable_and_retried_in_order()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var project = await new PostgresProjectStore(db).CreateAsync(
            NewProject(ActorId, "Telegram project"),
            CancellationToken.None);
        var options = ValidOptions(project.ProjectId);
        var store = CreateStore(db, options);
        var lease = Assert.IsType<TelegramPollerLeaseResult.Granted>(
            await store.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None));
        var failingStore = CreateStore(db, options, new ThrowingAuthorization());

        await Assert.ThrowsAsync<InvalidOperationException>(() => failingStore.ProcessAsync(
            NewRequest(lease.Generation, 11, "/implement telegram first retry"),
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingStore.ProcessAsync(
            NewRequest(lease.Generation, 12, "/implement telegram second retry"),
            CancellationToken.None));

        var higher = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 13, "/implement telegram higher"),
            CancellationToken.None));
        Assert.Equal(11, higher.NextOffset);

        var firstRetried = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 11, "/implement telegram first retry"),
            CancellationToken.None));
        Assert.Equal(12, firstRetried.NextOffset);

        var secondRetried = Assert.IsType<TelegramIntakeResult.Created>(await store.ProcessAsync(
            NewRequest(lease.Generation, 12, "/implement telegram second retry"),
            CancellationToken.None));
        Assert.Equal(14, secondRetried.NextOffset);
        Assert.Equal(3, await db.Tasks.CountAsync());
        Assert.Equal(0, await db.TelegramRetryableUpdates.CountAsync());
    }

    [Fact]
    public async Task Concurrent_first_lease_acquisition_grants_exactly_one_poller()
    {
        await using var firstDb = await fixture.CreateDbContextAsync();
        await using var secondDb = await fixture.CreateDbContextAsync();
        var options = ValidOptions(1);
        var firstStore = CreateStore(firstDb, options);
        var secondStore = CreateStore(secondDb, options);

        var results = await Task.WhenAll(
            firstStore.AcquireLeaseAsync(BotId, "poller-a", CancellationToken.None),
            secondStore.AcquireLeaseAsync(BotId, "poller-b", CancellationToken.None));

        Assert.Single(results, result => result is TelegramPollerLeaseResult.Granted);
        Assert.Single(results, result => result is TelegramPollerLeaseResult.Refused);
    }

    private static PostgresTelegramIntakeStore CreateStore(
        Persistence.ControlPlaneDbContext db,
        TelegramOptions options,
        ITelegramIntakeAuthorization? intakeAuthorization = null)
    {
        var directory = new TelegramDirectory(Options.Create(options));
        return new PostgresTelegramIntakeStore(
            db,
            directory,
            intakeAuthorization ?? new TelegramIntakeAuthorization(directory, new PostgresProjectStore(db)),
            Options.Create(options),
            TimeProvider.System);
    }

    private sealed class UnavailableAuthorization : ITelegramIntakeAuthorization
    {
        public Task<TelegramAuthorizationDecision> AuthorizeAsync(
            long senderNumericId,
            long chatId,
            long projectId,
            CancellationToken cancellationToken) =>
            Task.FromResult<TelegramAuthorizationDecision>(new TelegramAuthorizationDecision.Unavailable());
    }

    private sealed class ThrowingAuthorization : ITelegramIntakeAuthorization
    {
        public Task<TelegramAuthorizationDecision> AuthorizeAsync(
            long senderNumericId,
            long chatId,
            long projectId,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("transient authorization failure");
    }

    private static TelegramIntakeRequest NewRequest(
        long generation,
        long updateId,
        string text,
        long senderNumericId = SenderNumericId) => new()
        {
            BotId = BotId,
            SenderNumericId = senderNumericId,
            ChatId = ChatId,
            UpdateId = updateId,
            PollerGeneration = generation,
            MessageId = updateId,
            Text = text,
        };

    private static TelegramOptions ValidOptions(long projectId) => new()
    {
        Enabled = true,
        BotId = BotId,
        Senders = [new TelegramSenderOptions { NumericId = SenderNumericId, ActorId = ActorId }],
        Projects = [new TelegramProjectOptions { Alias = "telegram", ProjectId = projectId }],
        Bindings =
        [
            new TelegramChatBindingOptions
            {
                ChatId = ChatId,
                ProjectId = projectId,
                RepositoryUrl = "https://example.test/telegram",
                Branch = "main",
            },
        ],
    };

    private static NewProject NewProject(string owner, string displayName) => new()
    {
        OwnerActorId = owner,
        DisplayName = displayName,
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
