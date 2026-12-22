using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class PluginOperationsRegistration
{
    public static IServiceCollection AddPluginOperations(this IServiceCollection services)
    {
        services.AddSingleton<IPluginOperations, PluginOperations>();
        services.AddSingleton<IPluginTypeView, PluginTypesInMemory>();
        return services;
    }

    private sealed class PluginTypesInMemory : IPluginTypeView
    {
        public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
