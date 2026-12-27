namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The normalization shared by startup validation and runtime lookup for Telegram configuration values
/// that are not plain identifiers. Both paths call the same rule, so validation cannot accept a value
/// the directory later drops or looks up under a different key ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public static class TelegramConfigurationRules
{
    private static readonly HashSet<string> PlaceholderActors = new(StringComparer.OrdinalIgnoreCase)
    {
        "changeme",
        "change-me",
        "replace-me",
        "your-actor-id",
        "actor-id-here",
        "placeholder",
        "todo",
        "tbd",
    };

    /// <summary>
    /// The stored alias, or <see langword="null"/> with a problem when it cannot be a single token in
    /// <c>/implement &lt;project-alias&gt; &lt;reference&gt;</c>. Aliases are ASCII letters, digits,
    /// <c>.</c>, <c>_</c>, and <c>-</c>, starting with a letter or digit, compared case-sensitively.
    /// </summary>
    public static string? NormalizeAlias(string? alias, out string? problem)
    {
        if (IdentifierRules.Normalize(alias, out var identifierProblem) is not { } normalized)
        {
            problem = Describe(identifierProblem);
            return null;
        }

        if (!char.IsAsciiLetterOrDigit(normalized[0])
            || normalized.Any(character =>
                !char.IsAsciiLetterOrDigit(character)
                && character is not '.' and not '_' and not '-'))
        {
            problem = "it must be a single token of ASCII letters, digits, '.', '_' and '-', starting with a letter or digit";
            return null;
        }

        problem = null;
        return normalized;
    }

    /// <summary>
    /// The stored actor id, or <see langword="null"/> with a problem when it is missing, invalid, or an
    /// obvious configuration placeholder. The value is never echoed in the problem, so a mistaken
    /// secret cannot reach a startup log through the validation message.
    /// </summary>
    public static string? NormalizeActor(string? actorId, out string? problem)
    {
        if (IdentifierRules.Normalize(actorId, out var identifierProblem) is not { } normalized)
        {
            problem = Describe(identifierProblem);
            return null;
        }

        if (PlaceholderActors.Contains(normalized)
            || normalized.Contains('<', StringComparison.Ordinal)
            || normalized.Contains('>', StringComparison.Ordinal)
            || normalized.Contains("{{", StringComparison.Ordinal)
            || normalized.Contains("}}", StringComparison.Ordinal))
        {
            problem = "it must not be a placeholder";
            return null;
        }

        problem = null;
        return normalized;
    }

    private static string Describe(IdentifierProblem? problem) => problem switch
    {
        IdentifierProblem.Missing => "it is required",
        IdentifierProblem.TooLong => "it is too long",
        IdentifierProblem.ControlCharacter => "it contains a control character",
        null => "it is invalid",
        _ => throw new InvalidOperationException($"Unhandled identifier problem {problem.Value}."),
    };
}
