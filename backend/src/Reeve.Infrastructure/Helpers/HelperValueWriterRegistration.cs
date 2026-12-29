using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

internal static class HelperValueWriterRegistration
{
    public static IServiceCollection AddHelperValueWriter(this IServiceCollection services)
    {
        services.AddSingleton<HelperValueWriter>();
        services.AddBackendSiloService<HelperValueWriter>();
        services.AddSingleton<IAfterSiloStop>(provider => provider.GetRequiredService<HelperValueWriter>());
        return services;
    }
}
