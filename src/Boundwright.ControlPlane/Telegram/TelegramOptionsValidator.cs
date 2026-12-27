using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// Fails host construction when Telegram is enabled but incomplete, naming every coordinate that is
/// wrong. It mirrors <c>GitHubIntegrationOptionsValidator</c>, because a startup failure has to say
/// what to set and a fixed validation string cannot. SPEC §19, ADR-0051.
/// </summary>
public sealed class TelegramOptionsValidator : IValidateOptions<TelegramOptions>
{
    public ValidateOptionsResult Validate(string? name, TelegramOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var problems = options.Validate();
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(problems);
    }
}
