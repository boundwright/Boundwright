using System.Globalization;

namespace Boundwright.Contracts.Telegram;

/// <summary>
/// The one message a task's consensus produces. It is composed only from typed platform facts — the task id,
/// the repository URL, the pull request number, and the reviewed head SHA — so neither an instruction nor a
/// credential can reach it, and its length is bounded. SPEC §16.10, ADR-0055.
/// </summary>
/// <remarks>
/// The composer throws on an argument that cannot be a fact rather than substituting a default, because a
/// message that silently names the wrong task or PR is worse than a notification the caller must fix
/// ([SPEC §16.3](../../../SPEC.md#163-steering-modes)).
/// </remarks>
public static class TelegramConsensusMessage
{
    /// <summary>The longest message this composer produces. Telegram's own limit is far higher.</summary>
    public const int MaxLength = 512;

    /// <summary>The longest repository URL the message carries; a longer one is truncated, not rejected.</summary>
    public const int MaxRepositoryLength = 200;

    /// <summary>The longest head SHA the message carries: 40 hex characters for SHA-1, 64 for SHA-256.</summary>
    public const int MaxShaLength = 64;

    /// <summary>
    /// Composes the consensus message for one task revision. The repository URL is bounded and stripped of
    /// line breaks so a crafted URL cannot add a line to the message.
    /// </summary>
    public static string Compose(long taskId, string repositoryUrl, int pullRequestNumber, string headSha)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryUrl);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);

        var repository = Bound(repositoryUrl, MaxRepositoryLength);
        var sha = Bound(headSha, MaxShaLength);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Task {taskId} reached consensus: {repository} pull request #{pullRequestNumber} at {sha}.");
    }

    private static string Bound(string value, int maxLength)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, maxLength)];
        var written = 0;
        foreach (var character in value)
        {
            if (written == buffer.Length)
            {
                break;
            }

            // A line break or a control character would let untrusted text forge a second line.
            buffer[written++] = char.IsControl(character) ? ' ' : character;
        }

        return new string(buffer[..written]).TrimEnd();
    }
}
