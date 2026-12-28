using System.Text;
using Boundwright.Shared;
using Boundwright.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// The Telegram transport host. It long-polls Bot API updates, hands each one to the Control Plane's
// idempotent intake endpoint, and replies only when intake reports a creation. It holds no database
// connection and no allowlist: those belong to the Control Plane (ADR-0051, ADR-0054).
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

// The Bot API authenticates in the request path, so the framework's HttpClient logger would print the
// token in its "Sending HTTP request" line. Suppress that category for this host; its own client logs
// only a status or an exception type, never the URI (ADR-0051).
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);

// A token file wins over an inline value, for the same reason the Worker reads one: a Secret projected
// as a file is not in the process environment (SPEC §17 SEC-06). Loading it into configuration before
// options bind keeps the validator looking at the value the process will actually use.
var section = builder.Configuration.GetSection(TelegramAdapterOptions.SectionName);
var configured = section.Get<TelegramAdapterOptions>() ?? new TelegramAdapterOptions();
var fromFiles = new Dictionary<string, string?>(StringComparer.Ordinal);
if (!string.IsNullOrWhiteSpace(configured.BotTokenFile))
{
    fromFiles[$"{TelegramAdapterOptions.SectionName}:BotToken"] =
        (await File.ReadAllTextAsync(configured.BotTokenFile, Encoding.UTF8)).Trim();
}

if (!string.IsNullOrWhiteSpace(configured.ControlPlaneTokenFile))
{
    fromFiles[$"{TelegramAdapterOptions.SectionName}:ControlPlaneToken"] =
        (await File.ReadAllTextAsync(configured.ControlPlaneTokenFile, Encoding.UTF8)).Trim();
}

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

// The bot token is presented only to ApiBaseUrl. Refusing redirects keeps a 3xx from moving it to another
// host; the Bot API client never sets an Authorization header (ADR-0051).
builder.Services
    .AddHttpClient<ITelegramBotClient, TelegramBotClient>()
    .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<ITelegramControlPlaneClient, TelegramControlPlaneClient>();

builder.Services.AddSingleton<TelegramIntakeProcessor>();
builder.Services.AddSingleton<TelegramPoller>();
builder.Services.AddHostedService<TelegramPollingService>();

var host = builder.Build();
await host.RunAsync();
return 0;
