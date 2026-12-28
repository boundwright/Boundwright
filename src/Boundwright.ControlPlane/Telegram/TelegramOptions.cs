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
/// A disabled configuration is not read at all, so invalid leftovers neither start an integration nor
/// fail a deployment that has turned Telegram off.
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

    public TimeSpan PollerLeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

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

        if (PollerLeaseDuration <= TimeSpan.Zero)
        {
            problems.Add($"{SectionName}:PollerLeaseDuration must be positive.");
        }

        if (BotId <= 0)
        {
            problems.Add(
                $"{SectionName}:BotId must be a positive numeric Telegram bot id when {SectionName}:Enabled is true.");
        }

        ValidateSenders(problems);

        // A project id is usable only when at least one valid alias names it. A binding then has to
        // name one of those projects; a binding to an id without an alias cannot be reached by the
        // deterministic grammar and would be an enabled-but-unusable deployment.
        var configuredProjectIds = ValidateProjects(problems);
        ValidateBindings(problems, configuredProjectIds);

        return problems;
    }

    private void ValidateSenders(List<string> problems)
    {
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
            if (sender is null)
            {
                problems.Add($"{SectionName}:Senders[{index}] must not be null.");
                continue;
            }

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

            if (TelegramConfigurationRules.NormalizeActor(sender.ActorId, out var actorProblem) is null)
            {
                problems.Add(
                    $"{SectionName}:Senders[{index}]:ActorId is invalid: {actorProblem}.");
            }
        }
    }

    private HashSet<long> ValidateProjects(List<string> problems)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var projectIds = new HashSet<long>();
        var validAliases = 0;
        var projects = Projects ?? [];
        for (var index = 0; index < projects.Count; index++)
        {
            var project = projects[index];
            if (project is null)
            {
                problems.Add($"{SectionName}:Projects[{index}] must not be null.");
                continue;
            }

            var alias = TelegramConfigurationRules.NormalizeAlias(project.Alias, out var aliasProblem);
            if (alias is null)
            {
                problems.Add(
                    $"{SectionName}:Projects[{index}]:Alias is invalid: {aliasProblem}.");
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
                continue;
            }

            if (alias is not null)
            {
                projectIds.Add(project.ProjectId);
                validAliases++;
            }
        }

        if (validAliases == 0)
        {
            problems.Add(
                $"{SectionName}:Projects must contain at least one valid alias when {SectionName}:Enabled is true.");
        }

        return projectIds;
    }

    private void ValidateBindings(List<string> problems, HashSet<long> configuredProjectIds)
    {
        var bindings = Bindings ?? [];
        if (bindings.Count == 0)
        {
            problems.Add(
                $"{SectionName}:Bindings must contain at least one usable (chat, project) binding when {SectionName}:Enabled is true.");
        }

        var pairs = new HashSet<(long ChatId, long ProjectId)>();
        var usableBindings = 0;
        for (var index = 0; index < bindings.Count; index++)
        {
            if (ValidateBinding(bindings[index], index, configuredProjectIds, pairs, problems))
            {
                usableBindings++;
            }
        }

        if (bindings.Count > 0 && usableBindings == 0)
        {
            problems.Add(
                $"{SectionName}:Bindings must contain at least one usable (chat, project) binding when {SectionName}:Enabled is true.");
        }
    }

    private static bool ValidateBinding(
        TelegramChatBindingOptions? binding,
        int index,
        HashSet<long> configuredProjectIds,
        HashSet<(long ChatId, long ProjectId)> pairs,
        List<string> problems)
    {
        if (binding is null)
        {
            problems.Add($"{SectionName}:Bindings[{index}] must not be null.");
            return false;
        }

        var usable = true;
        usable &= ValidateChatId(binding, index, problems);
        usable &= ValidateProjectId(binding, index, configuredProjectIds, problems);
        usable &= ValidatePair(binding, pairs, problems);
        usable &= ValidateIdentifier(binding.RepositoryUrl, "RepositoryUrl", index, problems);
        usable &= ValidateIdentifier(binding.Branch, "Branch", index, problems);
        return usable;
    }

    private static bool ValidateChatId(
        TelegramChatBindingOptions binding,
        int index,
        List<string> problems)
    {
        if (binding.ChatId != 0)
        {
            return true;
        }

        problems.Add(
            $"{SectionName}:Bindings[{index}]:ChatId must be a Telegram chat id; negative group ids are supported.");
        return false;
    }

    private static bool ValidateProjectId(
        TelegramChatBindingOptions binding,
        int index,
        HashSet<long> configuredProjectIds,
        List<string> problems)
    {
        if (binding.ProjectId <= 0)
        {
            problems.Add(
                $"{SectionName}:Bindings[{index}]:ProjectId must be a positive project id.");
            return false;
        }

        if (configuredProjectIds.Contains(binding.ProjectId))
        {
            return true;
        }

        problems.Add(
            $"{SectionName}:Bindings[{index}]:ProjectId '{binding.ProjectId}' does not match any configured project alias.");
        return false;
    }

    private static bool ValidatePair(
        TelegramChatBindingOptions binding,
        HashSet<(long ChatId, long ProjectId)> pairs,
        List<string> problems)
    {
        if (binding.ChatId == 0
            || binding.ProjectId <= 0
            || pairs.Add((binding.ChatId, binding.ProjectId)))
        {
            return true;
        }

        problems.Add(
            $"{SectionName}:Bindings contains the pair '({binding.ChatId}, {binding.ProjectId})' more than once.");
        return false;
    }

    private static bool ValidateIdentifier(
        string? value,
        string name,
        int index,
        List<string> problems)
    {
        if (TaskTextRules.NormalizeIdentifier(value, out var problem) is not null)
        {
            return true;
        }

        problems.Add(
            $"{SectionName}:Bindings[{index}]:{name} is invalid: {Describe(problem)}.");
        return false;
    }

    private static string Describe(TaskFieldProblem? problem) => problem switch
    {
        TaskFieldProblem.Missing => "it is required",
        TaskFieldProblem.TooLong => "it is too long",
        TaskFieldProblem.InvalidCharacter => "it contains a control character",
        null => "it is invalid",
        _ => throw new InvalidOperationException($"Unhandled task field problem {problem.Value}."),
    };
}
