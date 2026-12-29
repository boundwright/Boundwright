using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The host's own composition, which is where the token-isolation mitigations live. Each test builds the
/// provider the host builds, so deleting the no-redirect handler or the logger filter fails here rather than
/// leaving the claim in ADR-0051 and the component map unpinned
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public sealed class TelegramHostRegistrationTests
{
    private const string Token = "123456:super-secret-bot-token";

    [Fact]
    public async Task A_redirect_is_not_followed_and_the_token_is_not_presented_to_the_other_host()
    {
        await using var destination = LoopbackHttpServer.AnsweringOk();
        await using var origin = LoopbackHttpServer.RedirectingTo(
            new Uri(destination.BaseAddress, $"{Uri.EscapeDataString($"bot{Token}")}/getUpdates"));
        using var host = await BuildHostAsync(transportAt: origin.BaseAddress);

        var bot = host.Services.GetRequiredService<ITelegramBotClient>();

        var result = await bot.GetUpdatesAsync(17, CancellationToken.None);

        // The 3xx is a failure, and the token in its target's path never left this process.
        Assert.IsType<TelegramUpdatesResult.Failed>(result);
        Assert.Empty(destination.RequestLines);
        var first = Assert.Single(origin.RequestLines);
        Assert.Contains($"bot{Uri.EscapeDataString(Token)}", first, StringComparison.Ordinal);
        Assert.Contains("getUpdates", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_framework_http_logger_writes_no_line_while_the_token_client_works()
    {
        await using var origin = LoopbackHttpServer.AnsweringOk();
        var logs = new CapturingLoggerProvider();
        using var host = await BuildHostAsync(transportAt: origin.BaseAddress, logs: logs);

        var bot = host.Services.GetRequiredService<ITelegramBotClient>();
        Assert.IsType<TelegramUpdatesResult.Received>(await bot.GetUpdatesAsync(17, CancellationToken.None));

        // The filter is on the one category whose line carries the URI, and only on it: the adapter's own
        // logger still reports, so a failure is not silenced along with the token.
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        Assert.False(factory.CreateLogger(TelegramHostRegistration.HttpClientLogCategory).IsEnabled(LogLevel.Trace));
        Assert.True(factory.CreateLogger<TelegramBotClient>().IsEnabled(LogLevel.Warning));
        Assert.DoesNotContain(
            logs.Messages,
            line => line.StartsWith(TelegramHostRegistration.HttpClientLogCategory, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bot_token_file_wins_over_the_inline_value()
    {
        var path = Path.Combine(Path.GetTempPath(), $"telegram-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(path, "987654:from-a-file\n");
        try
        {
            using var host = await BuildHostAsync(tokenFile: path);

            var options = host.Services.GetRequiredService<TelegramAdapterOptions>();

            Assert.Equal("987654:from-a-file", options.BotToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// The host's provider with its real handlers. <paramref name="transportAt"/> replaces the options instance
    /// the transport reads with a loopback URL — the production validator requires https, and the loopback
    /// server is http — so the handler under test is still the one the registration installs.
    /// </summary>
    private static async Task<IHost> BuildHostAsync(
        Uri? transportAt = null,
        CapturingLoggerProvider? logs = null,
        string? tokenFile = null)
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), $"telegram-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(contentRoot);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [],
            ContentRootPath = contentRoot,
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Telegram:BotId"] = "123456",
            ["Telegram:BotToken"] = Token,
            ["Telegram:BotTokenFile"] = tokenFile,
            ["Telegram:ApiBaseUrl"] = "https://api.telegram.test",
            ["Telegram:ControlPlaneBaseUrl"] = "http://control-plane.test/",
            ["Telegram:ControlPlaneToken"] = "control-plane-token",
        });

        // Set before the registration adds its filter, so the filter — not the test — is what silences the
        // framework's HTTP logger.
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        await builder.AddTelegramAdapterAsync();
        if (transportAt is not null)
        {
            builder.Services.AddSingleton(new TelegramAdapterOptions
            {
                BotId = 123456,
                BotToken = Token,
                ApiBaseUrl = transportAt.AbsoluteUri,
                ControlPlaneBaseUrl = "http://control-plane.test/",
                ControlPlaneToken = "control-plane-token",
            });
        }

        return builder.Build();
    }
}
