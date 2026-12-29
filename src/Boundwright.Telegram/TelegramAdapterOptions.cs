namespace Boundwright.Telegram;

/// <summary>
/// The Telegram transport host's configuration: the bot identity, the Bot API base URL, the Control
/// Plane credential, and the poll timing. It is separate from the Control Plane's
/// <c>ControlPlane:Telegram</c> section because the adapter holds no allowlist or project binding:
/// those are the Control Plane's attribution facts ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
/// <remarks>
/// The bot token is a credential. It is presented to <see cref="ApiBaseUrl"/> and to nothing else, never
/// logged, and never copied into a Control Plane request. A token file wins over an inline value for the
/// same reason the Worker reads one: a projected Secret is not in the process environment
/// (SPEC §17 SEC-06).
/// </remarks>
public sealed class TelegramAdapterOptions
{
    /// <summary>The configuration section the adapter binds.</summary>
    public const string SectionName = "Telegram";

    /// <summary>The numeric Telegram bot id, used for the poller lease and every intake request.</summary>
    public long BotId { get; set; }

    /// <summary>The BotFather token. It is never logged and never sent anywhere but <see cref="ApiBaseUrl"/>.</summary>
    public string? BotToken { get; set; }

    /// <summary>A file whose contents are the bot token, read once at startup. Wins over <see cref="BotToken"/>.</summary>
    public string? BotTokenFile { get; set; }

    /// <summary>
    /// The Bot API base URL. Production uses <c>https://api.telegram.org</c>; a test substitutes a fake
    /// through the same client. The bot token is presented only to this host.
    /// </summary>
    public string ApiBaseUrl { get; set; } = "https://api.telegram.org";

    /// <summary>Base URL of the Control Plane, for example <c>http://localhost:5031</c>. Required.</summary>
    public string? ControlPlaneBaseUrl { get; set; }

    /// <summary>
    /// The adapter's bearer token: a Development token whose subject is <c>telegram-bot</c> and which
    /// carries the <c>telegram</c> capability and no <c>project</c> claim
    /// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), [ADR-0003](../../../docs/adr/0003-development-jwt-authentication.md)).
    /// </summary>
    public string? ControlPlaneToken { get; set; }

    /// <summary>A file whose contents are the Control Plane token, read once at startup. Wins over the inline value.</summary>
    public string? ControlPlaneTokenFile { get; set; }

    /// <summary>The holder name recorded on the durable poller lease. It need not be globally unique.</summary>
    public string PollerOwnerId { get; set; } = "telegram-poller";

    /// <summary>How long Telegram holds a <c>getUpdates</c> request open. A failed poll backs off.</summary>
    public TimeSpan PollTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the loop waits after a failed Telegram or Control Plane call before retrying.</summary>
    public TimeSpan ErrorBackoff { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Every reason this configuration cannot start, or an empty list when it can. A startup failure
    /// names the setting, never its secret value. SPEC §19, ADR-0051.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (BotId <= 0)
        {
            problems.Add($"{SectionName}:BotId must be a positive numeric Telegram bot id.");
        }

        if (string.IsNullOrWhiteSpace(BotToken))
        {
            problems.Add($"{SectionName}:BotToken (or BotTokenFile) is required.");
        }

        if (!IsAbsoluteUrl(ApiBaseUrl, requireHttps: true))
        {
            problems.Add($"{SectionName}:ApiBaseUrl must be an absolute https URL.");
        }

        if (!IsAbsoluteUrl(ControlPlaneBaseUrl, requireHttps: false))
        {
            problems.Add($"{SectionName}:ControlPlaneBaseUrl must be an absolute http or https URL.");
        }

        if (string.IsNullOrWhiteSpace(ControlPlaneToken))
        {
            problems.Add($"{SectionName}:ControlPlaneToken (or ControlPlaneTokenFile) is required.");
        }

        if (string.IsNullOrWhiteSpace(PollerOwnerId)
            || PollerOwnerId.Length > 200
            || PollerOwnerId.Any(char.IsControl))
        {
            problems.Add($"{SectionName}:PollerOwnerId must be a non-empty identifier of at most 200 characters.");
        }

        if (PollTimeout <= TimeSpan.Zero)
        {
            problems.Add($"{SectionName}:PollTimeout must be positive.");
        }

        if (ErrorBackoff <= TimeSpan.Zero)
        {
            problems.Add($"{SectionName}:ErrorBackoff must be positive.");
        }

        return problems;
    }

    private static bool IsAbsoluteUrl(string? value, bool requireHttps)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        if (requireHttps)
        {
            return uri.Scheme == Uri.UriSchemeHttps;
        }

        return uri.Scheme is "http" or "https";
    }
}
