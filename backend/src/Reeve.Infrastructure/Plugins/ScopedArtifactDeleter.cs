using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins;

internal sealed class ScopedArtifactDeleter(IServiceScopeFactory scopeFactory) : IPluginInstalledArtifactDeleter
{
    public int TryDeleteInstalledArtifact(string pluginTypeId)
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IPluginInstalledArtifactDeleter>()
            .TryDeleteInstalledArtifact(pluginTypeId);
    }

    public int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc)
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IPluginInstalledArtifactDeleter>()
            .TryDeleteInstalledArtifactsBefore(pluginTypeId, artifactAgeCutoffUtc);
    }
}
