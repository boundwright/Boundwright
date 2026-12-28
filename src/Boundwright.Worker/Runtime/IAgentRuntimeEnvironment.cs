namespace Boundwright.Worker.Runtime;

/// <summary>
/// The variable names one coding runtime's image reads, and how the attempt's credential reaches it. One implementation
/// per runtime: the Worker renders an attempt Job through the runtime the operator selected, so adding Codex or a Copilot
/// adapter is a registration rather than another <c>PI_</c> constant in the shared contract (SPEC §16.7).
/// </summary>
/// <remarks>
/// The split exists because the names are not portable. Pi generates its own <c>models.json</c> from
/// <c>PI_API_KEY</c>/<c>PI_BASE_URL</c>/<c>PI_MODEL</c> at container start; Codex reads a credential the operator mounted at
/// <c>CODEX_HOME</c> and honours none of those; a Copilot image will differ again. A single contract that named Pi's
/// variables meant a Codex attempt received a credential under a name it never reads — the silent "started, did nothing"
/// failure SPEC §19 LC-09 forbids.
/// </remarks>
public interface IAgentRuntimeEnvironment
{
    /// <summary>The runtime's stable id, matching the image family and the Supervisor's adapter name.</summary>
    string RuntimeId { get; }

    /// <summary>
    /// The environment the Worker adds to the attempt container beyond <see cref="WorkspaceAgentEnvironment"/>. The
    /// attempt credential is a Secret reference supplied by the caller, never a literal — the caller chooses the Secret
    /// key so a runtime cannot widen what the Secret exposes.
    /// </summary>
    /// <param name="context">The values the runtime needs: Gateway address, model, and the Secret holding the credential.</param>
    IReadOnlyList<AgentEnvironmentVariable> Environment(AgentRuntimeContext context);

    /// <summary>
    /// The arguments that carry the attempt's instruction to the runtime, appended after the operator's own arguments. Pi
    /// takes a one-shot prompt as <c>--print &lt;text&gt;</c>; a runtime with no such form returns an empty list and is expected
    /// to read the instruction another way.
    /// </summary>
    IReadOnlyList<string> InstructionArguments(AgentRuntimeContext context) => [];
}

/// <summary>
/// The values a runtime needs to render its environment. Plain value data, so a render test asserts the contract without
/// a Kubernetes type (SPEC §16.8).
/// </summary>
public sealed record AgentRuntimeContext
{
    /// <summary>The Secret carrying the attempt and installation tokens. A runtime references it, never copies it.</summary>
    public required string SecretName { get; init; }

    /// <summary>The Secret key holding this runtime's credential.</summary>
    public required string CredentialSecretKey { get; init; }

    /// <summary>The OpenAI-compatible Gateway base URL an attempt's model calls go through.</summary>
    public required string GatewayBaseUrl { get; init; }

    /// <summary>The model id the operator configured. Never a request field (LLM-01).</summary>
    public required string Model { get; init; }

    /// <summary>The served model's context window, when the operator declared one.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>The model's maximum output tokens, when the operator declared one.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>
    /// The task revision's instruction: what the attempt is asked to do. It is the run's own text, so it is delivered to the
    /// runtime as a prompt rather than an environment variable, and only the runtime knows which flag carries it
    /// (SPEC §16.1).
    /// </summary>
    public required string Instruction { get; init; }
}

/// <summary>
/// One environment variable: a literal value, or a Secret reference. A closed pair rather than an optional-on-both record,
/// so a variable cannot be rendered with neither and silently become empty.
/// </summary>
public sealed record AgentEnvironmentVariable
{
    private AgentEnvironmentVariable(string name, string? value, string? secretName, string? secretKey)
    {
        Name = name;
        Value = value;
        SecretName = secretName;
        SecretKey = secretKey;
    }

    public string Name { get; }

    /// <summary>The literal value, or <see langword="null"/> when the variable is Secret-backed.</summary>
    public string? Value { get; }

    public string? SecretName { get; }

    public string? SecretKey { get; }

    /// <summary>Whether the value comes from a Secret, which is the only form a credential may take.</summary>
    public bool IsSecretBacked => SecretName is not null;

    public static AgentEnvironmentVariable Literal(string name, string value) =>
        new(name ?? throw new ArgumentNullException(nameof(name)), value ?? throw new ArgumentNullException(nameof(value)), null, null);

    public static AgentEnvironmentVariable FromSecret(string name, string secretName, string secretKey) =>
        new(name ?? throw new ArgumentNullException(nameof(name)),
            null,
            secretName ?? throw new ArgumentNullException(nameof(secretName)),
            secretKey ?? throw new ArgumentNullException(nameof(secretKey)));
}
