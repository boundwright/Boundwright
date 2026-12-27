using Boundwright.ControlPlane.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Tests;

/// <summary>
/// Telegram configuration is disabled by default and refuses host construction when enabled but
/// incomplete. A missing or ambiguous coordinate fails startup naming the value, rather than failing
/// the first update. SPEC §19, ADR-0051.
/// </summary>
public sealed class TelegramOptionsTests
{
    [Fact]
    public void Disabled_needs_no_coordinates()
    {
        var options = new TelegramOptions
        {
            Enabled = false,
            Senders =
            [
                new TelegramSenderOptions { NumericId = 0, ActorId = null },
            ],
        };

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void Enabled_with_every_coordinate_validates()
    {
        Assert.Empty(ValidOptions().Validate());
    }

    [Fact]
    public void Enabled_without_a_bot_id_names_the_bot_id()
    {
        var options = ValidOptions();
        options.BotId = 0;

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("ControlPlane:Telegram:BotId", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_without_senders_names_the_allowlist()
    {
        var options = ValidOptions();
        options.Senders.Clear();

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("ControlPlane:Telegram:Senders", StringComparison.Ordinal));
    }

    [Fact]
    public void A_duplicate_numeric_sender_id_is_refused_by_value()
    {
        var options = ValidOptions();
        options.Senders.Add(new TelegramSenderOptions { NumericId = 12345, ActorId = "another-actor" });

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("'12345'", StringComparison.Ordinal)
                && problem.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void A_sender_without_an_actor_is_refused()
    {
        var options = ValidOptions();
        options.Senders[0].ActorId = null;

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("Senders[0]:ActorId", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<actor-id>")]
    [InlineData("changeme")]
    [InlineData("{{actor}}")]
    public void A_placeholder_actor_is_refused(string actorId)
    {
        var options = ValidOptions();
        options.Senders[0].ActorId = actorId;

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("Senders[0]:ActorId", StringComparison.Ordinal)
                && problem.Contains("placeholder", StringComparison.Ordinal));
    }

    [Fact]
    public void A_validation_problem_does_not_echo_a_placeholder_actor_value()
    {
        var options = ValidOptions();
        options.Senders[0].ActorId = "<secret-actor-token>";

        var problems = options.Validate();

        Assert.Contains(
            problems,
            problem => problem.Contains("Senders[0]:ActorId", StringComparison.Ordinal));
        Assert.DoesNotContain(
            problems,
            problem => problem.Contains("secret-actor-token", StringComparison.Ordinal));
    }

    [Fact]
    public void A_null_collection_entry_is_refused_rather_than_throwing()
    {
        var options = ValidOptions();
        options.Senders.Add(null!);
        options.Projects.Add(null!);
        options.Bindings.Add(null!);

        var problems = options.Validate();

        Assert.Contains(problems, problem => problem.Contains("Senders[1]", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("Projects[1]", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("Bindings[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_without_a_project_alias_names_the_projects()
    {
        var options = ValidOptions();
        options.Projects.Clear();

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("ControlPlane:Telegram:Projects", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("project alias")]
    [InlineData("project/alias")]
    [InlineData("-project")]
    public void An_alias_that_cannot_be_one_command_token_is_refused(string alias)
    {
        var options = ValidOptions();
        options.Projects[0].Alias = alias;

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("Projects[0]:Alias", StringComparison.Ordinal));
    }

    [Fact]
    public void A_duplicate_project_alias_is_refused_after_normalization()
    {
        var options = ValidOptions();
        options.Projects.Add(new TelegramProjectOptions { Alias = "  boundwright  ", ProjectId = 99 });

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("'boundwright'", StringComparison.Ordinal)
                && problem.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_with_no_bindings_names_the_bindings()
    {
        var options = ValidOptions();
        options.Bindings.Clear();

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("ControlPlane:Telegram:Bindings", StringComparison.Ordinal));
    }

    [Fact]
    public void Negative_group_chat_ids_are_supported()
    {
        Assert.Empty(ValidOptions().Validate());
    }

    [Fact]
    public void One_chat_may_bind_two_projects()
    {
        var options = ValidOptions();
        options.Projects.Add(new TelegramProjectOptions { Alias = "second", ProjectId = 8 });
        options.Bindings.Add(new TelegramChatBindingOptions
        {
            ChatId = -100,
            ProjectId = 8,
            RepositoryUrl = "https://example.test/repo-b",
            Branch = "release",
        });

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void A_duplicate_chat_project_binding_is_refused_by_pair()
    {
        var options = ValidOptions();
        options.Bindings.Add(new TelegramChatBindingOptions
        {
            ChatId = -100,
            ProjectId = 7,
            RepositoryUrl = "https://example.test/duplicate",
            Branch = "other",
        });

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("(-100, 7)", StringComparison.Ordinal)
                && problem.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void A_binding_to_a_project_with_no_alias_is_refused()
    {
        var options = ValidOptions();
        options.Bindings[0].ProjectId = 99;

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("Bindings[0]:ProjectId '99'", StringComparison.Ordinal)
                && problem.Contains("does not match", StringComparison.Ordinal));
    }

    [Fact]
    public void A_binding_without_a_repository_url_or_branch_is_refused()
    {
        var options = ValidOptions();
        options.Bindings[0].RepositoryUrl = null;
        options.Bindings[0].Branch = null;

        var problems = options.Validate();
        Assert.Contains(
            problems,
            problem => problem.Contains("Bindings[0]:RepositoryUrl", StringComparison.Ordinal));
        Assert.Contains(
            problems,
            problem => problem.Contains("Bindings[0]:Branch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_enabled_with_invalid_coordinates()
    {
        var configuration = Configuration(
            ("ControlPlane:Telegram:Enabled", "true"),
            ("ControlPlane:Telegram:BotId", "0"));

        using var host = BuildHost(configuration);

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("ControlPlane:Telegram", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_host_starts_when_enabled_with_valid_coordinates()
    {
        using var host = BuildHost(ValidConfiguration());

        await host.StartAsync();

        Assert.True(host.Services.GetRequiredService<IOptions<TelegramOptions>>().Value.Enabled);
    }

    [Fact]
    public async Task The_host_starts_with_completely_absent_telegram_configuration()
    {
        using var host = BuildHost(Configuration());

        await host.StartAsync();

        Assert.False(host.Services.GetRequiredService<IOptions<TelegramOptions>>().Value.Enabled);
    }

    [Fact]
    public async Task The_host_starts_disabled_even_with_invalid_leftover_configuration()
    {
        var configuration = Configuration(
            ("ControlPlane:Telegram:Enabled", "false"),
            ("ControlPlane:Telegram:BotId", "0"),
            ("ControlPlane:Telegram:Senders:0:NumericId", "0"),
            ("ControlPlane:Telegram:Senders:0:ActorId", "<actor-id>"));

        using var host = BuildHost(configuration);

        await host.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<TelegramOptions>>().Value;
        Assert.False(options.Enabled);
    }

    private static IHost BuildHost(IConfiguration configuration) =>
        new HostBuilder()
            .ConfigureServices(services => services.AddTelegramIntake(configuration))
            .Build();

    private static TelegramOptions ValidOptions() => new()
    {
        Enabled = true,
        BotId = 123456,
        Senders =
        [
            new TelegramSenderOptions { NumericId = 12345, ActorId = "operator-a" },
        ],
        Projects =
        [
            new TelegramProjectOptions { Alias = "boundwright", ProjectId = 7 },
        ],
        Bindings =
        [
            new TelegramChatBindingOptions
            {
                ChatId = -100,
                ProjectId = 7,
                RepositoryUrl = "https://github.com/boundwright/Boundwright.git",
                Branch = "main",
            },
        ],
    };

    private static IConfiguration ValidConfiguration() => Configuration(
        ("ControlPlane:Telegram:Enabled", "true"),
        ("ControlPlane:Telegram:BotId", "123456"),
        ("ControlPlane:Telegram:Senders:0:NumericId", "12345"),
        ("ControlPlane:Telegram:Senders:0:ActorId", "operator-a"),
        ("ControlPlane:Telegram:Projects:0:Alias", "boundwright"),
        ("ControlPlane:Telegram:Projects:0:ProjectId", "7"),
        ("ControlPlane:Telegram:Bindings:0:ChatId", "-100"),
        ("ControlPlane:Telegram:Bindings:0:ProjectId", "7"),
        ("ControlPlane:Telegram:Bindings:0:RepositoryUrl", "https://github.com/boundwright/Boundwright.git"),
        ("ControlPlane:Telegram:Bindings:0:Branch", "main"));

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting =>
                new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
}
