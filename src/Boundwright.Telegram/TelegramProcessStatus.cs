namespace Boundwright.Telegram;

/// <summary>What the poller should do after one update was handed to intake.</summary>
public enum TelegramProcessStatus
{
    /// <summary>The update is terminal; the offset can move past it.</summary>
    Advanced,

    /// <summary>The Control Plane could not decide; retry the same update after a backoff.</summary>
    Retry,

    /// <summary>The poller lease is no longer this instance's; stop polling.</summary>
    Stale,

    /// <summary>The Control Plane refused the configured bot id; stop polling rather than retry forever.</summary>
    Fatal,
}
