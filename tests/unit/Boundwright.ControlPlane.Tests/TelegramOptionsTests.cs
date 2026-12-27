using Boundwright.ControlPlane.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public void A_duplicate_project_alias_is_refused_by_value()
    {
        var options = ValidOptions();
        options.Projects.Add(new TelegramProjectOptions { Alias = "boundwright", ProjectId = 99 });

        Assert.Contains(
            options.Validate(),
            problem => problem.Contains("'boundwright'", StringComparison.Ordinal)
                && problem.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_with_no_bindings_is_valid_because_an_unbound_chat_is_a_runtime_refusal()
    {
        var options = ValidOptions();
        options.Bindings.Clear();

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void One_chat_may_bind_two_projects()
    {
        var options = ValidOptions();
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
    public void The_host_refuses_to_start_when_enabled_with_invalid_coordinates()
    {
        var configuration = Configuration(
            ("ControlPlane:Telegram:Enabled", "true"),
            ("ControlPlane:Telegram:BotId", "0"));

        var services = new ServiceCollection();
        services.AddTelegramIntake(configuration);

        using var provider = services.BuildServiceProvider();
        var exception = Assert.ThrowsAny<Exception>(
            () => _ = provider.GetRequiredService<IOptions<TelegramOptions>>().Value);

        Assert.Contains("ControlPlane:Telegram", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_host_starts_disabled_with_no_telegram_keys()
    {
        var configuration = Configuration(("ControlPlane:Telegram:Enabled", "false"));

        var services = new ServiceCollection();
        services.AddTelegramIntake(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<TelegramOptions>>().Value;

        Assert.False(options.Enabled);
        Assert.Empty(options.Senders);
        Assert.Empty(options.Projects);
        Assert.Empty(options.Bindings);
    }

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

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting =>
                new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
}
