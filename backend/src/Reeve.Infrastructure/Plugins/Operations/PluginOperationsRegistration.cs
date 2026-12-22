using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class PluginOperationsRegistration
{
    public static IServiceCollection AddPluginOperations(this IServiceCollection services)
    {
        services.AddSingleton<IPluginOperations, PluginOperations>();
        return services;
    }
}
