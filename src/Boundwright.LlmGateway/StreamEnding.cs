namespace Boundwright.LlmGateway;

/// <summary>
/// How the provider's event sequence stopped. The three cases are the three endings the Gateway
/// must tell apart, because each ends the budget differently: a completed answer settles against
/// reported usage, a client that went away is a cancel, and a provider that broke mid-stream is a
/// failure — and both of the latter two charge rather than return the reservation.
/// SPEC LLM-03, LLM-04, ADR-0016.
/// </summary>
internal enum StreamEnding
{
    /// <summary>
    /// The sequence ended without an error. That includes a provider that closed a complete answer
    /// without <c>[DONE]</c>: the end of the body is not by itself a failure.
    /// </summary>
    Completed,

    /// <summary>The caller's token was cancelled, so nothing more can be written to it.</summary>
    ClientDisconnected,

    /// <summary>
    /// The read failed, timed out, was truncated mid-event, or the client connection broke while
    /// writing. Nothing more can be taken from the provider, and what was taken may have been billed.
    /// </summary>
    Broken,
}
