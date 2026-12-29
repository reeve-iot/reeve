using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Reeve.Infrastructure.Maintenance;

public static class MaintenanceStepServiceCollectionExtensions
{
    private static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromMinutes(2);

    public static IServiceCollection AddMaintenanceStep<TStep>(
        this IServiceCollection services, string name, TimeSpan period, TimeSpan? timeLimit = null)
        where TStep : class, IMaintenanceStep
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero);
        return services.AddStep<TStep>(name, period, timeLimit);
    }

    public static IServiceCollection AddMaintenanceStepOnRequest<TStep>(
        this IServiceCollection services, string name, TimeSpan? timeLimit = null)
        where TStep : class, IMaintenanceStep =>
        services.AddStep<TStep>(name, period: null, timeLimit);

    private static IServiceCollection AddStep<TStep>(
        this IServiceCollection services, string name, TimeSpan? period, TimeSpan? timeLimit)
        where TStep : class, IMaintenanceStep
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (services.Any(registered => registered.ImplementationInstance is MaintenanceStepDefinition definition && definition.Name == name))
        {
            throw new InvalidOperationException($"A maintenance step named '{name}' is already registered.");
        }

        var limit = timeLimit ?? DefaultTimeLimit;
        services.TryAddScoped<TStep>();
        services.AddSingleton(new MaintenanceStepDefinition(
            name, period, limit == Timeout.InfiniteTimeSpan ? null : limit, typeof(TStep)));
        return services;
    }
}
