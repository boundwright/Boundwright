namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// One server-configured project alias. An alias only names a candidate project; it grants nothing,
/// and the authorization checks decide whether the sender may act in the project it names
/// ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public sealed class TelegramProjectOptions
{
    /// <summary>The name a deterministic intake command may use.</summary>
    public string? Alias { get; set; }

    /// <summary>The platform project the alias names.</summary>
    public long ProjectId { get; set; }
}
