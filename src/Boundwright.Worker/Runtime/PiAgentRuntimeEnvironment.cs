namespace Boundwright.Worker.Runtime;

/// <summary>
/// Pi's own environment contract, as the documented <c>agent-pi</c> image reads it. Pi is provider-agnostic: at container
/// start its entrypoint writes a per-session <c>models.json</c> from these values, and refuses to start when the model is
/// unset. The attempt credential reaches it as <c>PI_API_KEY</c>, which is the one name the entrypoint turns into that
/// file — never the upstream provider key (LLM-01, SPEC §16.7).
/// </summary>
/// <remarks>
/// These constants live here rather than in <see cref="WorkspaceAgentEnvironment"/> because they are Pi's, not the
/// platform's: a Codex or Copilot attempt reads different names and must not be rendered with these. See
/// <see cref="IAgentRuntimeEnvironment"/>.
/// </remarks>
public sealed class PiAgentRuntimeEnvironment : IAgentRuntimeEnvironment
{
    /// <summary>The runtime id the image family and the Supervisor's adapter share.</summary>
    public const string Id = "pi";

    public const string AttemptToken = "PI_API_KEY";
    public const string GatewayBaseUrl = "PI_BASE_URL";
    public const string Model = "PI_MODEL";
    public const string ContextWindow = "PI_CONTEXT_WINDOW";
    public const string MaxOutputTokens = "PI_MAX_OUTPUT_TOKENS";

    public string RuntimeId => Id;

    /// <summary>
    /// Pi's one-shot form. <c>--print</c> sends the prompt, runs the turn, and exits, which is the shape an attempt wants;
    /// without it Pi starts an interactive session that waits for input and never does the task (observed on the K3s run,
    /// #117). The text travels as an argument, not an environment variable, so it is not inherited by a command the model
    /// runs.
    /// </summary>
    public IReadOnlyList<string> InstructionArguments(AgentRuntimeContext context) =>
    [
        "--print",
        context.Instruction,
    ];

    public IReadOnlyList<AgentEnvironmentVariable> Environment(AgentRuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var variables = new List<AgentEnvironmentVariable>
        {
            AgentEnvironmentVariable.FromSecret(AttemptToken, context.SecretName, context.CredentialSecretKey),
            AgentEnvironmentVariable.Literal(GatewayBaseUrl, context.GatewayBaseUrl),
            // The entrypoint refuses to start without this, which is exactly the observed failure when the Worker set only
            // the base URL: the container pulled, started, and died with "PI_MODEL is required and is not set" (#117).
            AgentEnvironmentVariable.Literal(Model, context.Model),
        };

        // Declared only when the operator set them: an unset capability keeps Pi's own defaults, and writing a guessed
        // window into the Pod would be a value nobody measured (SPEC §19).
        if (context.ContextWindow is { } contextWindow)
        {
            variables.Add(AgentEnvironmentVariable.Literal(
                ContextWindow, contextWindow.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (context.MaxOutputTokens is { } maxOutputTokens)
        {
            variables.Add(AgentEnvironmentVariable.Literal(
                MaxOutputTokens, maxOutputTokens.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return variables;
    }
}
