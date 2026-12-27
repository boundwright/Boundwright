using System.Security.Claims;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Projects;
using Boundwright.ControlPlane.Telegram;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// The four ordered attribution checks from ADR-0051, exercised without a Telegram transport. The
/// tests include cases where more than one refusal condition is true, because the first failure must
/// decide a single closed reason. The ownership change case proves the predicate is read per request,
/// exactly as ordinary task creation reads it.
/// </summary>
public sealed class TelegramIntakeAuthorizationTests
{
    private const long Sender = 12345;
    private const long Chat = -100;
    private const long ProjectA = 7;
    private const long ProjectB = 8;
    private const string Actor = "operator-a";

    [Fact]
    public async Task An_unknown_sender_is_SenderNotAllowlisted()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        var authorizer = Authorizer(ValidOptions(), store);

        var decision = await authorizer.AuthorizeAsync(999, Chat, ProjectA, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.SenderNotAllowlisted,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task An_actor_who_owns_nothing_gets_NoOwnedProject_even_when_the_project_is_foreign_and_unbound()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, "somebody-else");
        var authorizer = Authorizer(ValidOptions(), store);

        // Both check 2 and checks 3 and 4 fail. The first failure is the only reason recorded.
        var decision = await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.NoOwnedProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task A_sender_not_owning_the_target_gets_SenderDoesNotOwnProject_even_when_the_chat_is_unbound()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, "somebody-else");
        store.Add(ProjectB, Actor);
        var options = ValidOptions();
        options.Bindings.Clear();
        var authorizer = Authorizer(options, store);

        // The actor owns ProjectB, so check 2 passes. Both ownership of ProjectA and the binding fail;
        // ownership is the stronger claim and is the reason the record must name.
        var decision = await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task An_owned_project_without_a_chat_binding_is_ChatProjectUnbound()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        var options = ValidOptions();
        options.Bindings.Clear();
        var authorizer = Authorizer(options, store);

        var decision = await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.ChatProjectUnbound,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task One_actor_can_use_two_owned_projects_in_one_chat_with_each_binding()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        store.Add(ProjectB, Actor);
        var options = ValidOptions();
        options.Bindings.Add(new TelegramChatBindingOptions
        {
            ChatId = Chat,
            ProjectId = ProjectB,
            RepositoryUrl = "https://example.test/repo-b",
            Branch = "release",
        });
        var authorizer = Authorizer(options, store);

        var a = Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None));
        var b = Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectB, CancellationToken.None));

        Assert.Equal(ProjectA, a.ProjectId);
        Assert.Equal("https://example.test/repo-a", a.RepositoryUrl);
        Assert.Equal("main", a.Branch);
        Assert.Equal(ProjectB, b.ProjectId);
        Assert.Equal("https://example.test/repo-b", b.RepositoryUrl);
        Assert.Equal("release", b.Branch);
    }

    [Fact]
    public async Task An_ownership_change_applies_on_the_next_authorization()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        store.Add(ProjectB, Actor);
        var authorizer = Authorizer(ValidOptions(), store);

        Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None));

        store.ChangeOwner(ProjectA, "somebody-else");

        var decision = await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None);
        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task Telegram_and_the_rest_task_surface_share_the_ownership_predicate()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        store.Add(ProjectB, Actor);
        var authorizer = Authorizer(ValidOptions(), store);
        var user = Principal(Actor, ProjectA);

        var telegram = Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None));
        var rest = Assert.IsType<ProjectResolution.Resolved>(
            await ProjectIdentity.ResolveAsync(user, store, CancellationToken.None));

        Assert.Equal(telegram.ProjectId, rest.ProjectId);

        // The same owner change refuses both surfaces on the next evaluation. Telegram still passes
        // check 2 because the actor owns ProjectB, so the reason is specifically the target's ownership.
        store.ChangeOwner(ProjectA, "somebody-else");

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(
                await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None)).Reason);
        Assert.IsType<ProjectResolution.Refused>(
            await ProjectIdentity.ResolveAsync(user, store, CancellationToken.None));
    }

    [Fact]
    public void The_refusal_vocabulary_is_closed_and_ordered()
    {
        Assert.Equal(
            [
                TelegramRefusalReason.SenderNotAllowlisted,
                TelegramRefusalReason.NoOwnedProject,
                TelegramRefusalReason.SenderDoesNotOwnProject,
                TelegramRefusalReason.ChatProjectUnbound,
            ],
            TelegramRefusalReason.All);
    }

    private static TelegramIntakeAuthorization Authorizer(TelegramOptions options, FakeProjectStore store) =>
        new(new TelegramDirectory(Options.Create(options)), store);

    private static TelegramOptions ValidOptions() => new()
    {
        Enabled = true,
        BotId = 123456,
        Senders =
        [
            new TelegramSenderOptions { NumericId = Sender, ActorId = Actor },
        ],
        Projects =
        [
            new TelegramProjectOptions { Alias = "project-a", ProjectId = ProjectA },
            new TelegramProjectOptions { Alias = "project-b", ProjectId = ProjectB },
        ],
        Bindings =
        [
            new TelegramChatBindingOptions
            {
                ChatId = Chat,
                ProjectId = ProjectA,
                RepositoryUrl = "https://example.test/repo-a",
                Branch = "main",
            },
        ],
    };

    private static ClaimsPrincipal Principal(string actorId, long projectId) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, actorId),
                new Claim(ProjectIdentity.ClaimType, projectId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ],
            "test"));

    /// <summary>
    /// A project store whose ownership can change between calls. It has no persistence, so these are
    /// pure authorization-order tests; the real store's ownership update is covered by the PostgreSQL
    /// integration test that CI runs.
    /// </summary>
    private sealed class FakeProjectStore : IProjectStore
    {
        private readonly Dictionary<long, Project> _projects = [];

        public void Add(long projectId, string ownerActorId) =>
            _projects[projectId] = new Project(
                projectId,
                ownerActorId,
                $"project-{projectId}",
                DateTimeOffset.UnixEpoch);

        public void ChangeOwner(long projectId, string ownerActorId) =>
            _projects[projectId] = _projects[projectId] with { OwnerActorId = ownerActorId };

        public Task<Project> CreateAsync(NewProject project, CancellationToken cancellationToken)
        {
            var id = _projects.Count == 0 ? 1 : _projects.Keys.Max() + 1;
            _projects[id] = new Project(
                id,
                project.OwnerActorId,
                project.DisplayName,
                project.CreatedAt);
            return Task.FromResult(_projects[id]);
        }

        public Task<Project?> FindOwnedAsync(
            long projectId,
            string ownerActorId,
            CancellationToken cancellationToken) =>
            Task.FromResult(
                _projects.TryGetValue(projectId, out var project)
                    && string.Equals(project.OwnerActorId, ownerActorId, StringComparison.Ordinal)
                        ? project
                        : null);

        public Task<bool> OwnsAnyAsync(string ownerActorId, CancellationToken cancellationToken) =>
            Task.FromResult(_projects.Values.Any(project =>
                string.Equals(project.OwnerActorId, ownerActorId, StringComparison.Ordinal)));
    }
}
