using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginStoredArtifactPopulator
{
    Task<bool> TryPopulateStoredArtifactAsync(Guid repositoryId, string version, CancellationToken cancellationToken);
}

internal sealed class ScopedStoredArtifactPopulator(IServiceScopeFactory scopeFactory) : IPluginStoredArtifactPopulator
{
    public async Task<bool> TryPopulateStoredArtifactAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var populator = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
        return await populator.TryPopulateStoredArtifactAsync(repositoryId, version, cancellationToken)
            .ConfigureAwait(false);
    }
}
