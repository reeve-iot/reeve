using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginArtifactRePull
{
    Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken);
}

internal sealed class ScopedArtifactRePull(IServiceScopeFactory scopeFactory) : IPluginArtifactRePull
{
    public async Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var rePull = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
        return await rePull.EnsureArtifactPresentAsync(repositoryId, version, cancellationToken).ConfigureAwait(false);
    }
}
