using Boundwright.Contracts.Lifecycle;

namespace Boundwright.ControlPlaneClients;

/// <summary>
/// One command in a Control Plane command-pull body. The Worker forwards that body verbatim on its control surface, so
/// the two readers decode one wire contract rather than two copies that can drift when a field is added to
/// <see cref="WorkerCommand"/>. SPEC §16.4, ADR-0045.
/// </summary>
public sealed record CommandPullCommand(
    long CommandId,
    long RunId,
    long Sequence,
    AgentCommandType Type,
    int Attempt,
    string? FinalizationToken,
    DateTimeOffset? CredentialExpiresAt,
    DeliveryMode Mode,
    string? Message,
    long? GracePeriodSeconds,
    IReadOnlyList<FinalizationAction>? Actions)
{
    /// <summary>The command as the loop holds it, with the wire seconds converted to a duration.</summary>
    public WorkerCommand ToWorkerCommand() => new(
        CommandId,
        RunId,
        Sequence,
        Type,
        Attempt,
        FinalizationToken,
        CredentialExpiresAt,
        Mode,
        Message,
        GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
        Actions ?? []);
}
