using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins.Builds;

internal static class PluginBuildsRegistration
{
    internal static IServiceCollection AddPluginBuilds(this IServiceCollection services)
    {
        services.AddSingleton<IPluginBuilds, PluginBuilds>();
        services.AddSingleton<IInstalledPluginBuilds, InstalledPluginBuilds>();
        services.AddScoped<IRecordedRelease, RecordedRelease>();
        return services;
    }
}
