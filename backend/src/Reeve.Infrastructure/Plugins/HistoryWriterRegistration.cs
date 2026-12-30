using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins;

internal static class HistoryWriterRegistration
{
    public static IServiceCollection AddHistoryWriter(this IServiceCollection services)
    {
        services.AddSingleton<IHistoryStore, HistoryStore>();
        services.AddSingleton<HistoryWriter>();
        services.AddSingleton<IAfterSiloStop>(provider => provider.GetRequiredService<HistoryWriter>());
        return services;
    }
}
