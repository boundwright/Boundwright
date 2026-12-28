namespace Boundwright.Worker.ControlPlane;

/// <summary>
/// The outcome of stopping one lease epoch's attempt. The loop releases a lease only after <see cref="Stopped"/>;
/// a denied or failed stop is retried on a later pass and never reported as "the Pod is gone" (SPEC §16.8, §19).
/// </summary>
public enum WorkspaceStopResult
{
    /// <summary>The Job and Secret are gone, or the namespace is already gone.</summary>
    Stopped,

    /// <summary>The cluster refused one of the deletes. The Worker takes no new work and keeps retrying.</summary>
    AuthorityDenied,

    /// <summary>The API server or timeout failed the stop. The attempt stays queued for a retry.</summary>
    Failed,
}
