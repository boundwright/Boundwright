using Boundwright.ControlPlane.Tasks;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The Control Plane's Telegram configuration: the bot identity, the numeric-sender allowlist, the
/// project aliases, and the trusted <c>(chat, project)</c> bindings. It is disabled by default so an
/// existing deployment that has never configured Telegram starts exactly as before
/// ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
/// <remarks>
/// Validation is all-or-nothing at startup: an enabled integration with a missing or ambiguous
/// coordinate refuses host construction instead of failing the first update. The checks live on the
/// options rather than on the host so a test can name every problem without booting a server.
/// </remarks>
public sealed class TelegramOptions
{
    /// <summary>The configuration section the Control Plane binds. ADR-0051.</summary>
    public const string SectionName = "ControlPlane:Telegram";

    /// <summary>
    /// Whether this host resolves Telegram senders. False by default, so a deployment that does not use
    /// Telegram needs none of the coordinates below.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The numeric Telegram bot id. It is required when <see cref="Enabled"/> is true.</summary>
    public long BotId { get; set; }

    /// <summary>The numeric-id to platform-actor allowlist.</summary>
    public List<TelegramSenderOptions> Senders { get; set; } = [];

    /// <summary>The server-configured project aliases. An alias names a candidate and grants nothing.</summary>
    public List<TelegramProjectOptions> Projects { get; set; } = [];

    /// <summary>The trusted <c>(chat, project)</c> repository and branch bindings.</summary>
    public List<TelegramChatBindingOptions> Bindings { get; set; } = [];

    /// <summary>
    /// Every reason this configuration cannot start, or an empty list when it can. Disabled configuration
    /// is valid whatever it contains, because no code reads it in that state. SPEC §19, ADR-0051.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        if (!Enabled)
        {
            return [];
        }

        var problems = new List<string>();

        if (BotId <= 0)
        {
            problems.Add(
                $"{SectionName}:BotId must be a positive numeric Telegram bot id when {SectionName}:Enabled is true.");
        }

        var senders = Senders ?? [];
        if (senders.Count == 0)
        {
            problems.Add(
                $"{SectionName}:Senders must contain at least one numeric sender id when {SectionName}:Enabled is true.");
        }

        var senderIds = new HashSet<long>();
        for (var index = 0; index < senders.Count; index++)
        {
            var sender = senders[index];
            if (sender.NumericId <= 0)
            {
                problems.Add(
                    $"{SectionName}:Senders[{index}]:NumericId must be a positive Telegram numeric id.");
            }
            else if (!senderIds.Add(sender.NumericId))
            {
                problems.Add(
                    $"{SectionName}:Senders contains the numeric id '{sender.NumericId}' more than once.");
            }

            if (IdentifierRules.Normalize(sender.ActorId, out var actorProblem) is null)
            {
                problems.Add(
                    $"{SectionName}:Senders[{index}]:ActorId is invalid: {Describe(actorProblem)}.");
            }
        }

        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var projects = Projects ?? [];
        for (var index = 0; index < projects.Count; index++)
        {
            var project = projects[index];
            if (IdentifierRules.Normalize(project.Alias, out var aliasProblem) is not { } alias)
            {
                problems.Add(
                    $"{SectionName}:Projects[{index}]:Alias is invalid: {Describe(aliasProblem)}.");
            }
            else if (!aliases.Add(alias))
            {
                problems.Add(
                    $"{SectionName}:Projects contains the alias '{alias}' more than once.");
            }

            if (project.ProjectId <= 0)
            {
                problems.Add(
                    $"{SectionName}:Projects[{index}]:ProjectId must be a positive project id.");
            }
        }

        var bindings = Bindings ?? [];
        var pairs = new HashSet<(long ChatId, long ProjectId)>();
        for (var index = 0; index < bindings.Count; index++)
        {
            var binding = bindings[index];
            if (binding.ChatId == 0)
            {
                problems.Add(
                    $"{SectionName}:Bindings[{index}]:ChatId must be a Telegram chat id.");
            }

            if (binding.ProjectId <= 0)
            {
                problems.Add(
                    $"{SectionName}:Bindings[{index}]:ProjectId must be a positive project id.");
            }

            if (binding.ChatId != 0
                && binding.ProjectId > 0
                && !pairs.Add((binding.ChatId, binding.ProjectId)))
            {
                problems.Add(
                    $"{SectionName}:Bindings contains the pair '({binding.ChatId}, {binding.ProjectId})' more than once.");
            }

            if (TaskTextRules.NormalizeIdentifier(binding.RepositoryUrl, out var urlProblem) is null)
            {
                problems.Add(
                    $"{SectionName}:Bindings[{index}]:RepositoryUrl is invalid: {Describe(urlProblem)}.");
            }

            if (TaskTextRules.NormalizeIdentifier(binding.Branch, out var branchProblem) is null)
            {
                problems.Add(
                    $"{SectionName}:Bindings[{index}]:Branch is invalid: {Describe(branchProblem)}.");
            }
        }

        return problems;
    }

    private static string Describe(IdentifierProblem? problem) => problem switch
    {
        IdentifierProblem.Missing => "it is required",
        IdentifierProblem.TooLong => "it is too long",
        IdentifierProblem.ControlCharacter => "it contains a control character",
        null => "it is invalid",
        _ => throw new InvalidOperationException($"Unhandled identifier problem {problem.Value}."),
    };

    private static string Describe(TaskFieldProblem? problem) => problem switch
    {
        TaskFieldProblem.Missing => "it is required",
        TaskFieldProblem.TooLong => "it is too long",
        TaskFieldProblem.InvalidCharacter => "it contains a control character",
        null => "it is invalid",
        _ => throw new InvalidOperationException($"Unhandled task field problem {problem.Value}."),
    };
}
