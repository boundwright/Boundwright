using System.Security.Claims;
using Boundwright.Contracts.Lifecycle;
using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Authorization;
using Boundwright.ControlPlane.Projects;
using Boundwright.ControlPlane.Telegram;
using Microsoft.AspNetCore.Authorization;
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
        var authorizer = Authorizer(ValidOptions(), store);

        // The actor owns ProjectB, so check 2 passes. Both ownership of ProjectA and the binding fail;
        // ownership is the stronger claim and is the reason the record must name.
        var decision = await authorizer.AuthorizeAsync(Sender, Chat + 1, ProjectA, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task An_owned_project_without_a_chat_binding_is_ChatProjectUnbound()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        var authorizer = Authorizer(ValidOptions(), store);

        var decision = await authorizer.AuthorizeAsync(Sender, Chat + 1, ProjectA, CancellationToken.None);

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
    public void Configured_aliases_resolve_to_their_exact_project_ids()
    {
        var directory = Directory(ValidOptions());

        Assert.True(directory.TryResolveProject("project-a", out var a));
        Assert.True(directory.TryResolveProject("project-b", out var b));
        Assert.Equal(ProjectA, a);
        Assert.Equal(ProjectB, b);
    }

    [Fact]
    public void Unknown_empty_and_whitespace_aliases_do_not_resolve()
    {
        var directory = Directory(ValidOptions());

        Assert.False(directory.TryResolveProject("unknown", out _));
        Assert.False(directory.TryResolveProject(string.Empty, out _));
        Assert.False(directory.TryResolveProject("   ", out _));
    }

    [Fact]
    public void Alias_lookup_and_configuration_validation_share_normalization()
    {
        var options = ValidOptions();
        options.Projects[0].Alias = "  project-a  ";

        Assert.Empty(options.Validate());

        var directory = Directory(options);
        Assert.True(directory.TryResolveProject("project-a", out var exact));
        Assert.True(directory.TryResolveProject("  project-a  ", out var padded));
        Assert.Equal(ProjectA, exact);
        Assert.Equal(ProjectA, padded);
    }

    [Fact]
    public void Aliases_are_case_sensitive()
    {
        var directory = Directory(ValidOptions());

        Assert.True(directory.TryResolveProject("project-a", out _));
        Assert.False(directory.TryResolveProject("PROJECT-A", out _));
    }

    [Fact]
    public async Task A_valid_alias_never_grants_ownership()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, "somebody-else");
        store.Add(ProjectB, Actor);
        var options = ValidOptions();
        var directory = Directory(options);

        Assert.True(directory.TryResolveProject("project-a", out var projectId));

        var decision = await Authorizer(options, store)
            .AuthorizeAsync(Sender, Chat, projectId, CancellationToken.None);

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(decision).Reason);
    }

    [Fact]
    public async Task Resolving_an_alias_then_authorizing_returns_the_binding_for_that_project()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectB, Actor);
        var options = ValidOptions();
        options.Bindings.Add(new TelegramChatBindingOptions
        {
            ChatId = Chat,
            ProjectId = ProjectB,
            RepositoryUrl = "https://example.test/repo-b",
            Branch = "release",
        });
        var directory = Directory(options);

        Assert.True(directory.TryResolveProject("project-b", out var projectId));
        var decision = await Authorizer(options, store)
            .AuthorizeAsync(Sender, Chat, projectId, CancellationToken.None);

        var authorized = Assert.IsType<TelegramAuthorizationDecision.Authorized>(decision);
        Assert.Equal(ProjectB, authorized.ProjectId);
        Assert.Equal("https://example.test/repo-b", authorized.RepositoryUrl);
        Assert.Equal("release", authorized.Branch);
    }

    [Fact]
    public async Task Disabled_Telegram_cannot_authorize_even_with_complete_valid_configuration()
    {
        var options = ValidOptions();
        options.Enabled = false;
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        var directory = Directory(options);
        var authorizer = new TelegramIntakeAuthorization(directory, store);

        Assert.False(directory.Enabled);
        Assert.False(directory.TryResolveActor(Sender, out _));
        Assert.False(directory.TryResolveProject("project-a", out _));
        Assert.False(directory.TryGetBinding(Chat, ProjectA, out _));
        Assert.IsType<TelegramAuthorizationDecision.Unavailable>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None));
    }

    [Fact]
    public void Disabled_Telegram_with_leftover_invalid_configuration_has_no_active_directory()
    {
        var options = new TelegramOptions
        {
            Enabled = false,
            BotId = 0,
            Senders =
            [
                new TelegramSenderOptions { NumericId = Sender, ActorId = "<actor-id>" },
                new TelegramSenderOptions { NumericId = Sender, ActorId = "<actor-id>" },
            ],
            Projects =
            [
                new TelegramProjectOptions { Alias = "project alias", ProjectId = 0 },
            ],
            Bindings =
            [
                new TelegramChatBindingOptions
                {
                    ChatId = 0,
                    ProjectId = 0,
                    RepositoryUrl = null,
                    Branch = null,
                },
            ],
        };

        // Disabled configuration is not validated or read, so neither a duplicate nor an incomplete
        // entry can become an active mapping behind the disabled flag.
        var directory = Directory(options);

        Assert.False(directory.Enabled);
        Assert.False(directory.TryResolveActor(Sender, out _));
        Assert.False(directory.TryResolveProject("project-a", out _));
        Assert.False(directory.TryGetBinding(Chat, ProjectA, out _));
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
    public async Task Telegram_and_REST_share_the_ownership_predicate()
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

        // This compares ownership only. The REST endpoint's capability policy and audit write are
        // separate decisions, and the intentional tasks-capability difference is the next test.
        store.ChangeOwner(ProjectA, "somebody-else");

        Assert.Equal(
            TelegramRefusalReason.SenderDoesNotOwnProject,
            Assert.IsType<TelegramAuthorizationDecision.Refused>(
                await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None)).Reason);
        Assert.IsType<ProjectResolution.Refused>(
            await ProjectIdentity.ResolveAsync(user, store, CancellationToken.None));
    }

    [Fact]
    public async Task An_owner_without_tasks_is_allowed_by_Telegram_and_refused_by_the_REST_capability_gate()
    {
        var store = new FakeProjectStore();
        store.Add(ProjectA, Actor);
        var authorizer = Authorizer(ValidOptions(), store);
        var requirement = new CapabilityRequirement(ControlPlaneCapabilities.Tasks);

        var withoutTasks = new AuthorizationHandlerContext(
            [requirement],
            Principal(Actor, ProjectA),
            resource: null);
        await new CapabilityAuthorizationHandler().HandleAsync(withoutTasks);

        Assert.IsType<TelegramAuthorizationDecision.Authorized>(
            await authorizer.AuthorizeAsync(Sender, Chat, ProjectA, CancellationToken.None));
        Assert.False(withoutTasks.HasSucceeded);

        var withTasks = new AuthorizationHandlerContext(
            [requirement],
            Principal(Actor, ProjectA, ControlPlaneCapabilities.Tasks),
            resource: null);
        await new CapabilityAuthorizationHandler().HandleAsync(withTasks);

        Assert.True(withTasks.HasSucceeded);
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

    private static TelegramDirectory Directory(TelegramOptions options) =>
        new(Options.Create(options));

    private static TelegramIntakeAuthorization Authorizer(TelegramOptions options, FakeProjectStore store) =>
        new(Directory(options), store);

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

    private static ClaimsPrincipal Principal(string actorId, long projectId, params string[] capabilities)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, actorId),
            new(ProjectIdentity.ClaimType, projectId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        claims.AddRange(capabilities.Select(capability => new Claim("capabilities", capability)));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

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
