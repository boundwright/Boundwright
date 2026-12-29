using Microsoft.Extensions.Options;

namespace Boundwright.ControlPlane.Telegram;

/// <summary>
/// Wires the Telegram attribution surface into the Control Plane. It is separate from the adapter on
/// purpose: this host owns the allowlist, the bindings, and the ownership decision, while the adapter
/// only carries updates ([ADR-0051](../../../../docs/adr/0051-telegram-adapter.md)).
/// </summary>
public static class TelegramRegistration
{
    public static IServiceCollection AddTelegramIntake(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The default is disabled, so an existing deployment needs no Telegram keys. When enabled, the
        // validator names every missing or ambiguous coordinate and refuses host construction. SPEC §19.
        services
            .AddOptions<TelegramOptions>()
            .Bind(configuration.GetSection(TelegramOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<TelegramOptions>, TelegramOptionsValidator>();

        services.AddSingleton<ITelegramDirectory, TelegramDirectory>();
        services.AddScoped<ITelegramIntakeAuthorization, TelegramIntakeAuthorization>();
        services.AddScoped<ITelegramIntakeStore, PostgresTelegramIntakeStore>();
        services.AddScoped<ITelegramNotificationStore, PostgresTelegramNotificationStore>();

        return services;
    }
}
