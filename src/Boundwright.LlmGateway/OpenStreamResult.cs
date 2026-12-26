namespace Boundwright.LlmGateway;

/// <summary>
/// The result of opening a provider stream: either the response to read, or the refusal the caller
/// returns unchanged. Two types rather than one record with a nullable member, so the caller cannot
/// proceed to read a stream that was never opened. SPEC LLM-04.
/// </summary>
internal abstract record OpenStreamResult
{
    private OpenStreamResult()
    {
    }

    /// <summary>The provider opened a stream. Reading it is the caller's job.</summary>
    internal sealed record Opened(ProviderStreamResponse Stream) : OpenStreamResult;

    /// <summary>The stream never opened, and the charge for the attempt is already recorded.</summary>
    internal sealed record Failed(GatewayOutcome Outcome) : OpenStreamResult;
}
