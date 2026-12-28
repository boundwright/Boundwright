using System.Text.Json;
using System.Text.Json.Serialization;

namespace Boundwright.ControlPlaneClients;

/// <summary>
/// The one JSON dialect these clients speak to the Control Plane. The API serializes enums as their names —
/// <c>"Kill"</c>, <c>"Accepted"</c>, <c>"Immediate"</c> — because SPEC §12.3's examples are written that way, and a client
/// without the matching reader cannot deserialize a single command. The omission was not theoretical: it threw
/// <c>JsonException: The JSON value could not be converted to AgentCommandType</c> inside the Worker's command pull, and
/// because the deserialization happens on a background service that exception took the whole Worker process down with
/// exit 133 whenever an operator submitted a <c>Kill</c> (measured on the local install, #117).
/// </summary>
/// <remarks>
/// One shared instance rather than a new options object per client, so a client added later cannot reintroduce the same
/// mismatch. The converters are read-only after first use, which is what makes a static instance safe for concurrent
/// callers.
/// </remarks>
public static class ControlPlaneJson
{
    /// <summary>The options every <c>ControlPlane*Client</c> uses.</summary>
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        // Web defaults give the camelCase property names the API writes.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        // allowIntegerValues: false — the API publishes the names the SPEC's examples use, and a bare number is an
        // implementation detail of the enum, not part of the contract. A numeric value in a body is refused rather than
        // silently meaning whichever member happens to hold that ordinal.
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return options;
    }
}
