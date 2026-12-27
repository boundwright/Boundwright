using Boundwright.Contracts.Telegram;
using Boundwright.ControlPlane.Tasks;
using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// The configuration-backed implementation of <see cref="ITelegramDirectory"/>. It maps numeric ids to
/// actors, aliases to project ids, and <c>(chat, project)</c> pairs to trusted repository coordinates;
/// it does not call Telegram and holds no mutable state. ADR-0051.
/// </summary>
public sealed class TelegramDirectory : ITelegramDirectory
{
    private readonly Dictionary<long, string> _senders;
    private readonly Dictionary<string, long> _projects;
    private readonly Dictionary<(long ChatId, long ProjectId), TelegramProjectBinding> _bindings;

    public TelegramDirectory(IOptions<TelegramOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var value = options.Value;
        Enabled = value.Enabled;

        // A disabled integration reads no configuration at all. This is deliberately not a refusal
        // reason: the sender was never evaluated because the feature is off.
        if (!Enabled)
        {
            _senders = [];
            _projects = [];
            _bindings = [];
            return;
        }

        // Build from the same validation the host runs, so an enabled-but-invalid configuration cannot
        // be half-read and the directory can never silently drop an entry validation accepted.
        var problems = value.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Invalid Telegram configuration: {string.Join(" ", problems)}");
        }

        _senders = BuildSenders(value.Senders);
        _projects = BuildProjects(value.Projects);
        _bindings = BuildBindings(value.Bindings);
    }

    public bool Enabled { get; }

    public bool TryResolveActor(long senderNumericId, out string actorId)
    {
        if (_senders.TryGetValue(senderNumericId, out var resolved))
        {
            actorId = resolved;
            return true;
        }

        actorId = string.Empty;
        return false;
    }

    public bool TryResolveProject(string alias, out long projectId)
    {
        projectId = 0;
        return TelegramConfigurationRules.NormalizeAlias(alias, out _) is { } normalized
            && _projects.TryGetValue(normalized, out projectId);
    }

    public bool TryGetBinding(
        long chatId,
        long projectId,
        [NotNullWhen(true)] out TelegramProjectBinding? binding)
    {
        if (_bindings.TryGetValue((chatId, projectId), out var resolved))
        {
            binding = resolved;
            return true;
        }

        binding = null;
        return false;
    }

    private static Dictionary<long, string> BuildSenders(IEnumerable<TelegramSenderOptions>? senders)
    {
        var result = new Dictionary<long, string>();
        foreach (var sender in senders ?? [])
        {
            if (TelegramConfigurationRules.NormalizeActor(sender.ActorId, out _) is { } actorId)
            {
                result.Add(sender.NumericId, actorId);
            }
        }

        return result;
    }

    private static Dictionary<string, long> BuildProjects(IEnumerable<TelegramProjectOptions>? projects)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var project in projects ?? [])
        {
            if (TelegramConfigurationRules.NormalizeAlias(project.Alias, out _) is { } alias)
            {
                result.Add(alias, project.ProjectId);
            }
        }

        return result;
    }

    private static Dictionary<(long ChatId, long ProjectId), TelegramProjectBinding> BuildBindings(
        IEnumerable<TelegramChatBindingOptions>? bindings)
    {
        var result = new Dictionary<(long ChatId, long ProjectId), TelegramProjectBinding>();
        foreach (var binding in bindings ?? [])
        {
            if (binding.ChatId == 0
                || binding.ProjectId <= 0
                || TaskTextRules.NormalizeIdentifier(binding.RepositoryUrl, out _) is not { } repositoryUrl
                || TaskTextRules.NormalizeIdentifier(binding.Branch, out _) is not { } branch)
            {
                continue;
            }

            result.Add(
                (binding.ChatId, binding.ProjectId),
                new TelegramProjectBinding(binding.ChatId, binding.ProjectId, repositoryUrl, branch));
        }

        return result;
    }
}
