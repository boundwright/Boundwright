namespace Boundwright.ControlPlaneClients;

/// <summary>
/// The Control Plane's command-pull body. The Worker returns it byte-for-byte from its control surface, so the
/// Control Plane client and the assigned Supervisor's client read the same shape; a field added here reaches both
/// without a second record to edit. SPEC §16.4, ADR-0045.
/// </summary>
public sealed record CommandPullBody(
    long NextSequence,
    bool HasMore,
    IReadOnlyList<CommandPullCommand> Commands)
{
    public CommandBatch ToBatch() =>
        new([.. Commands.Select(command => command.ToWorkerCommand())], NextSequence, HasMore);
}
