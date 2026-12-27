using System.Text;

namespace Boundwright.Supervisor;

/// <summary>
/// Where the assigned Supervisor reaches the Worker's control surface, and the per-run capability it presents there.
/// The Supervisor holds no Control Plane credential: every Control Plane call is made by the Worker under its own
/// credential, and this capability is what lets the Worker know which assignment is asking. SPEC §6.2, ADR-0045.
/// </summary>
public sealed class SupervisorControlSurfaceOptions
{
    public const string SectionName = "Supervisor:ControlSurface";

    /// <summary>The Worker control surface's base URL, for example <c>http://boundwright-worker.platform:8081</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The per-run control-surface capability. Never a Control Plane token; never logged.</summary>
    public string? Capability { get; set; }

    /// <summary>
    /// A file whose contents are the capability, read once at startup. The attempt's Supervisor-only Secret projects it
    /// as a file, so the value is not in <c>/proc/&lt;pid&gt;/environ</c> and a child cannot inherit it.
    /// SPEC §17 SEC-06, ADR-0045.
    /// </summary>
    public string? CapabilityFile { get; set; }

    /// <summary>How long an empty command pull waits before asking again. SPEC §16.4.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the Supervisor confirms the Worker's registration is still live. SPEC §19, ADR-0025.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Reads <see cref="SectionName"/> and refuses an assignment it cannot authenticate. Called before the host is
    /// built, so a missing URL or capability is a startup refusal rather than a first call that could not succeed.
    /// SPEC §19 LC-09, ADR-0045.
    /// </summary>
    public static SupervisorControlSurfaceOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<SupervisorControlSurfaceOptions>()
            ?? new SupervisorControlSurfaceOptions();

        // A mounted Secret wins over an inline value for the same reason the Worker's token file does: a file is not
        // visible in the process environment and is not inherited by a child (SPEC §17 SEC-06).
        if (!string.IsNullOrWhiteSpace(options.CapabilityFile))
        {
            options.Capability = File.ReadAllText(options.CapabilityFile, Encoding.UTF8).Trim();
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl)
            || !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUrl)
            || baseUrl.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException(
                $"{SectionName}:BaseUrl is required and must be an absolute URL; the assigned Supervisor must know which Worker control surface to call (SPEC §6.2, ADR-0045).");
        }

        if (string.IsNullOrWhiteSpace(options.Capability))
        {
            throw new InvalidOperationException(
                $"{SectionName}:Capability or CapabilityFile is required; the tuple is identity, not proof of possession (SPEC §11.3, ADR-0045).");
        }

        if (options.PollInterval <= TimeSpan.Zero || options.HeartbeatInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{SectionName} poll and heartbeat intervals must be positive.");
        }

        return options;
    }
}
