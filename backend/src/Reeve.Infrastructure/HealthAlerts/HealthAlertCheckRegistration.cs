using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed record HealthAlertCheckRegistration(Type Check);

public static class HealthAlertServiceCollectionExtensions
{
    public static IServiceCollection AddHealthAlertCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IHealthAlertCheck
    {
        services.AddScoped<TCheck>();
        services.AddSingleton(new HealthAlertCheckRegistration(typeof(TCheck)));
        return services;
    }
}
