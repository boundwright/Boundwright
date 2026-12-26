namespace Boundwright.LlmGateway;

/// <summary>
/// What one pass over the provider's events left behind, so the outcome can be decided from facts
/// rather than from flags a reader has to trace through the loop.
/// </summary>
/// <param name="Started">
/// True once the first event was written. It is what distinguishes "the provider answered nothing"
/// from "the provider answered and then broke", and only the first can be refused with an ordinary
/// status because no byte reached the client.
/// </param>
/// <param name="ObservedUsage">
/// The last usage the provider reported. Absence is meaningful and stays null: the reservation is
/// then settled as unknown rather than assumed free. SPEC LLM-02, LLM-03.
/// </param>
/// <param name="Ending">How the sequence stopped.</param>
internal sealed record StreamRun(
    bool Started,
    ChatCompletionUsage? ObservedUsage,
    StreamEnding Ending);
