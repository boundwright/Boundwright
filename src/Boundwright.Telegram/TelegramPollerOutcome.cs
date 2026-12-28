namespace Boundwright.Telegram;

/// <summary>Why the poller stopped, so the host can tell a normal drain from a lost lease.</summary>
public enum TelegramPollerOutcome
{
    /// <summary>The host is stopping, or the loop was cancelled.</summary>
    Stopped,

    /// <summary>Another instance holds the durable poller lease; this instance does not poll.</summary>
    LeaseRefused,

    /// <summary>The lease expired and another instance may have taken it; do not keep polling.</summary>
    LeaseLost,

    /// <summary>The Control Plane refused the configured bot id; retrying cannot fix it.</summary>
    Fatal,

    /// <summary>The Control Plane could not grant a lease; the host backs off and asks again.</summary>
    Unavailable,
}
