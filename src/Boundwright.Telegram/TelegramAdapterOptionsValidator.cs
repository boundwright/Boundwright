using Microsoft.Extensions.Options;

namespace Boundwright.Telegram;

/// <summary>
/// Fails host construction when the adapter is incomplete, naming every setting that is wrong. It is the
/// same all-or-nothing shape the Control Plane's Telegram validator has, because a bot that starts and
/// then fails every poll is harder to diagnose than one that never starts
/// ([ADR-0051](../../../docs/adr/0051-telegram-adapter.md), SPEC §19).
/// </summary>
public sealed class TelegramAdapterOptionsValidator : IValidateOptions<TelegramAdapterOptions>
{
    public ValidateOptionsResult Validate(string? name, TelegramAdapterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var problems = options.Validate();
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(problems);
    }
}
