using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Builds;

internal interface IInstalledPluginBuilds
{
    Task<PluginBuildRef.Artifact?> FindAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken);
}

internal sealed class InstalledPluginBuilds(
    IServiceScopeFactory scopes, IHostRuntimeVersion host, IOptions<PluginsOptions> options) : IInstalledPluginBuilds
{
    public async Task<PluginBuildRef.Artifact?> FindAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installed = await db.PluginInstallations.AsNoTracking()
            .Where(row => row.PluginTypeId == pluginTypeId
                && db.PluginPoolAssignments.Any(assignment => assignment.PluginTypeId == pluginTypeId && assignment.PoolId == poolId))
            .OrderByDescending(row => row.UpdatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return installed is null || (options.Value.RequireSignature && installed.SignatureStatus != SignatureStatus.Verified)
            ? null
            : PluginBuildRef.OfManifest(
                installed.PluginTypeId, installed.ArtifactSha256, installed.RepositoryId, installed.InstalledVersion, installed.ArtifactManifestJson, host);
    }
}
