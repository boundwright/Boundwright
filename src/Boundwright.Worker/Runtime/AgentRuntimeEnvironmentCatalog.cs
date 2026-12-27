using System.Collections.Frozen;

namespace Boundwright.Worker.Runtime;

/// <summary>
/// The runtime-id to <see cref="IAgentRuntimeEnvironment"/> lookup. One registration per coding runtime, so an operator's
/// configured id selects the environment contract instead of every runtime sharing Pi's names (SPEC §16.7).
/// </summary>
/// <remarks>
/// A configured id that is not registered is a startup refusal rather than a fallback to Pi: rendering a Codex image with
/// <c>PI_*</c> variables would start a container that reads none of them and does nothing, which is the silent failure
/// SPEC §19 LC-09 forbids. The catalog is a read-only table, not request state, so it is safe for several instances.
/// </remarks>
public static class AgentRuntimeEnvironmentCatalog
{
    private static readonly FrozenDictionary<string, IAgentRuntimeEnvironment> Runtimes =
        new IAgentRuntimeEnvironment[]
        {
            new PiAgentRuntimeEnvironment(),
        }.ToFrozenDictionary(runtime => runtime.RuntimeId, StringComparer.Ordinal);

    /// <summary>The runtime ids the Worker can render an attempt for.</summary>
    public static IReadOnlyCollection<string> Ids => Runtimes.Keys;

    /// <summary>Whether <paramref name="runtimeId"/> is a registered runtime.</summary>
    public static bool Contains(string? runtimeId) =>
        runtimeId is not null && Runtimes.ContainsKey(runtimeId);

    /// <summary>
    /// The environment contract for <paramref name="runtimeId"/>. Throws rather than falling back, so an unregistered id
    /// is a startup failure an operator sees instead of an attempt that starts and reads nothing.
    /// </summary>
    public static IAgentRuntimeEnvironment Get(string runtimeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeId);

        return Runtimes.TryGetValue(runtimeId, out var runtime)
            ? runtime
            : throw new InvalidOperationException(
                $"The agent runtime '{runtimeId}' is not registered. Registered: {string.Join(", ", Runtimes.Keys)} "
                + "(SPEC §16.7, §19 LC-09).");
    }
}
