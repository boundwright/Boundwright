namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// One numeric Telegram sender id and the platform actor it resolves to. The numeric id is the only
/// place a Telegram identity becomes a platform actor, and the mapping is read at startup
/// ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public sealed class TelegramSenderOptions
{
    /// <summary>The sender's numeric Telegram id. It is an external identity, so it is never minted here.</summary>
    public long NumericId { get; set; }

    /// <summary>The platform actor id the numeric id names.</summary>
    public string? ActorId { get; set; }
}
