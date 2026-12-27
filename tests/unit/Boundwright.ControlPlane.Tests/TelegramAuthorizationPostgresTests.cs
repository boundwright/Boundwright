using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Projects;
using Boundwright.ControlPlane.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The PostgreSQL half of the Telegram attribution decision: the "owns any project" and "owns this
/// project" predicates read the durable rows rather than an in-memory snapshot, so an ownership change
/// applies on the next authorization. CI runs this class; it needs the real database fixture.
/// </summary>
public sealed class TelegramAuthorizationPostgresTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long Sender = 12345;
    private const long Chat = -100;
    private const string Actor = "telegram-owner";
    private const string OtherActor = "telegram-other";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task An_owner_change_refuses_the_next_authorization_and_then_NoOwnedProject_when_the_last_project_moves()
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projects = new PostgresProjectStore(db);
        var projectA = await projects.CreateAsync(NewProject(Actor, "project-a"), CancellationToken.None);
        await projects.CreateAsync(NewProject(Actor, "project-b"), CancellationToken.None);

        var authorizer = new TelegramIntakeAuthorization(
            new TelegramDirectory(Options.Create(OptionsFor(projectA.ProjectId))),
            projects);

        Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, projectA.ProjectId, CancellationToken.None));

        var record = await db.Projects.SingleAsync(p => p.ProjectId == projectA.ProjectId);
        record.OwnerActorId = OtherActor;
        await db.SaveChangesAsync();

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(
                await authorizer.AuthorizeAsync(Sender, Chat, projectA.ProjectId, CancellationToken.None)).Reason);

        var otherProject = await db.Projects.SingleAsync(p => p.OwnerActorId == Actor);
        otherProject.OwnerActorId = OtherActor;
        await db.SaveChangesAsync();

        Assert.Equal(
            TelegramRefusalReason.NoOwnedProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(
                await authorizer.AuthorizeAsync(Sender, Chat, projectA.ProjectId, CancellationToken.None)).Reason);
    }

    private static NewProject NewProject(string owner, string name) => new()
    {
        OwnerActorId = owner,
        DisplayName = name,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static TelegramOptions OptionsFor(long projectId) => new()
    {
        Enabled = true,
        BotId = 123456,
        Senders =
        [
            new TelegramSenderOptions { NumericId = Sender, ActorId = Actor },
        ],
        Projects =
        [
            new TelegramProjectOptions { Alias = "project-a", ProjectId = projectId },
        ],
        Bindings =
        [
            new TelegramChatBindingOptions
            {
                ChatId = Chat,
                ProjectId = projectId,
                RepositoryUrl = "https://example.test/repo",
                Branch = "main",
            },
        ],
    };
}
