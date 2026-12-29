using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Boundwright.Telegram;

/// <summary>
/// The Telegram host's composition, in one place so a test can build the same provider the host builds. Two of
/// these registrations are security properties, not wiring: the Bot API token travels in the request path, so
/// the framework's <c>HttpClient</c> logger is silenced and the Bot API handler refuses redirects
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)). Both are pinned by
/// <c>TelegramHostRegistrationTests</c>.
/// </summary>
public static class TelegramHostRegistration
{
    /// <summary>The logger category whose lines would carry the token-bearing Bot API URI.</summary>
    public const string HttpClientLogCategory = "System.Net.Http.HttpClient";

    /// <summary>
    /// Registers the adapter: options and their validator, the credential files, both HTTP clients, the
    /// processor, the poller, and its hosted service.
    /// </summary>
    public static async Task<IHostApplicationBuilder> AddTelegramAdapterAsync(
        this IHostApplicationBuilder builder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The Bot API authenticates in the request path, so the framework's HttpClient logger would print the
        // token in its "Sending HTTP request" line. Suppress that category for this host; its own client logs
        // only a status or an exception type, never the URI (ADR-0051).
        builder.Logging.AddFilter(HttpClientLogCategory, LogLevel.None);

        var fromFiles = await ReadCredentialFilesAsync(builder.Configuration, cancellationToken);
        if (fromFiles.Count > 0)
        {
            builder.Configuration.AddInMemoryCollection(fromFiles);
        }

        builder.Services
            .AddOptions<TelegramAdapterOptions>()
            .Bind(builder.Configuration.GetSection(TelegramAdapterOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<TelegramAdapterOptions>, TelegramAdapterOptionsValidator>();
        builder.Services.AddSingleton(static provider =>
            provider.GetRequiredService<IOptions<TelegramAdapterOptions>>().Value);
        builder.Services.AddSingleton(TimeProvider.System);

        // The bot token is presented only to ApiBaseUrl. Refusing redirects keeps a 3xx from moving it to
        // another host; the Bot API client never sets an Authorization header (ADR-0051).
        builder.Services
            .AddHttpClient<ITelegramBotClient, TelegramBotClient>()
            .ConfigurePrimaryHttpMessageHandler(static () => CreateBotApiHandler());
        builder.Services.AddHttpClient<ITelegramControlPlaneClient, TelegramControlPlaneClient>();

        builder.Services.AddSingleton<TelegramIntakeProcessor>();
        builder.Services.AddSingleton<TelegramNotificationProcessor>();
        builder.Services.AddSingleton<TelegramPoller>();
        builder.Services.AddHostedService<TelegramPollingService>();

        return builder;
    }

    /// <summary>
    /// The Bot API's primary handler. It refuses redirects so a 3xx cannot present the path token to another
    /// host.
    /// </summary>
    private static HttpClientHandler CreateBotApiHandler() => new() { AllowAutoRedirect = false };

    /// <summary>
    /// Reads a token file over an inline value, for the same reason the Worker reads one: a Secret projected
    /// as a file is not in the process environment (SPEC §17 SEC-06). The values are loaded into configuration
    /// before options bind, so the validator sees the value the process will actually use.
    /// </summary>
    private static async Task<Dictionary<string, string?>> ReadCredentialFilesAsync(
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configured =
            configuration.GetSection(TelegramAdapterOptions.SectionName).Get<TelegramAdapterOptions>()
            ?? new TelegramAdapterOptions();
        var fromFiles = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(configured.BotTokenFile))
        {
            fromFiles[$"{TelegramAdapterOptions.SectionName}:BotToken"] =
                (await File.ReadAllTextAsync(configured.BotTokenFile, Encoding.UTF8, cancellationToken))
                .Trim();
        }

        if (!string.IsNullOrWhiteSpace(configured.ControlPlaneTokenFile))
        {
            fromFiles[$"{TelegramAdapterOptions.SectionName}:ControlPlaneToken"] =
                (await File.ReadAllTextAsync(configured.ControlPlaneTokenFile, Encoding.UTF8, cancellationToken))
                .Trim();
        }

        return fromFiles;
    }
}
