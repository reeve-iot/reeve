using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Builds;

internal interface IInstalledPluginBuilds
{
    Task<PluginBuildRef.Artifact?> FindAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class InstalledPluginBuilds(
    IServiceScopeFactory scopes, IHostRuntimeVersion host, IOptions<PluginsOptions> options) : IInstalledPluginBuilds
{
    public async Task<PluginBuildRef.Artifact?> FindAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var canonical = pluginTypeId.Trim().ToLowerInvariant();
        await using var scope = scopes.CreateAsyncScope();
        var installed = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking()
            .Where(row => row.PluginTypeId == canonical)
            .OrderByDescending(row => row.UpdatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return installed is null || (options.Value.RequireSignature && installed.SignatureStatus != SignatureStatus.Verified)
            ? null
            : PluginBuildRef.OfManifest(
                installed.PluginTypeId, installed.ArtifactSha256, installed.RepositoryId, installed.InstalledVersion, installed.ArtifactManifestJson, host);
    }
}
