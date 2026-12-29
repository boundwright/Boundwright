namespace Boundwright.Telegram.Tests;

/// <summary>
/// Startup validation is all-or-nothing and names every missing coordinate without echoing a credential.
/// A bot that starts with a missing token fails every poll; one that starts with an http Bot API base URL
/// sends its token in clear text ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), SPEC §19).
/// </summary>
public sealed class TelegramAdapterOptionsTests
{
    private static TelegramAdapterOptions Valid() => new()
    {
        BotId = 123456,
        BotToken = "123456:fake-bot-token",
        ApiBaseUrl = "https://api.telegram.test",
        ControlPlaneBaseUrl = "http://control-plane.test",
        ControlPlaneToken = "control-plane-token",
    };

    [Fact]
    public void A_complete_configuration_is_valid()
    {
        Assert.Empty(Valid().Validate());
    }

    [Fact]
    public void Every_missing_coordinate_is_named()
    {
        var options = new TelegramAdapterOptions
        {
            BotId = 0,
            ApiBaseUrl = "not-a-url",
            PollerOwnerId = string.Empty,
            PollTimeout = TimeSpan.Zero,
            ErrorBackoff = TimeSpan.Zero,
        };

        var problems = options.Validate();

        Assert.Contains(problems, problem => problem.Contains("BotId", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("BotToken", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("ApiBaseUrl", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("ControlPlaneBaseUrl", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("ControlPlaneToken", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("PollerOwnerId", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("PollTimeout", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("ErrorBackoff", StringComparison.Ordinal));
    }

    [Fact]
    public void An_http_bot_api_base_url_is_refused_but_a_local_control_plane_may_use_http()
    {
        var insecureBot = Valid();
        insecureBot.ApiBaseUrl = "http://api.telegram.test";

        Assert.Contains(
            insecureBot.Validate(),
            problem => problem.Contains("ApiBaseUrl must be an absolute https URL", StringComparison.Ordinal));
        Assert.Empty(Valid().Validate());
    }

    [Fact]
    public void A_validation_message_never_echoes_the_bot_token()
    {
        const string Token = "123456:super-secret-bot-token";
        var options = Valid();
        options.BotToken = Token;
        options.ApiBaseUrl = "http://not-https.test";

        var problems = options.Validate();

        Assert.NotEmpty(problems);
        Assert.DoesNotContain(problems, problem => problem.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public void The_validator_turns_the_problems_into_a_startup_failure()
    {
        var result = new TelegramAdapterOptionsValidator().Validate(null, new TelegramAdapterOptions());

        Assert.False(result.Succeeded);
        var failures = result.Failures;
        Assert.NotNull(failures);
        Assert.NotEmpty(failures);
    }
}
