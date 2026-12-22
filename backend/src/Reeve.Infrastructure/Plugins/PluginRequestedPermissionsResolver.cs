using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginRequestedPermissionsResolver
{
    public static PluginManifestPermissions FromFactory(IPluginFactory factory) =>
        new(
            factory.RequestedPermissions?.ToArray() ?? Array.Empty<string>(),
            Array.Empty<string>(),
            factory.RequestedDeviceTypes?.ToArray() ?? Array.Empty<string>(),
            factory.RequestedHosts?.ToArray() ?? Array.Empty<string>());

    public static PluginManifestPermissions WithoutInstallation(IPluginFactory factory) =>
        factory is PooledPluginFactory pooled ? WithoutInstallation(pooled.Build, FromFactory(factory)) : FromFactory(factory);

    public static PluginManifestPermissions WithoutInstallation(PluginBuildRef build, PluginManifestPermissions declared) =>
        build is PluginBuildRef.Artifact ? PluginManifestPermissions.Empty : declared;

    internal static (Guid RepositoryId, PluginManifestPermissions Requested) OfInstallation(
        PluginInstallation installation, string? releaseManifestJson, PluginManifestPermissions declared)
    {
        var manifestJson = string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
            ? releaseManifestJson
            : installation.ArtifactManifestJson;
        if (string.IsNullOrWhiteSpace(manifestJson))
            return (installation.RepositoryId, declared);

        try
        {
            return (installation.RepositoryId, PluginReleaseManifest.ParseManifest(manifestJson).Permissions);
        }
        catch (PluginInstallFailedException)
        {
            return (installation.RepositoryId, declared);
        }
    }

    internal static async Task<(Guid RepositoryId, PluginManifestPermissions Requested)?> ResolveInstalledAsync(
        IReadOnlyList<PluginInstallation> installations, string pluginTypeId, PluginManifestPermissions declared,
        IPluginReleaseManifests releases, CancellationToken cancellationToken)
    {
        var installation = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        if (installation is null)
            return null;

        string? releaseManifestJson = null;
        if (string.IsNullOrWhiteSpace(installation.ArtifactManifestJson))
        {
            releaseManifestJson = await releases
                .ReadManifestJsonAsync(installation.RepositoryId, installation.InstalledVersion, cancellationToken)
                .ConfigureAwait(false);
        }

        return OfInstallation(installation, releaseManifestJson, declared);
    }

    public static async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> ResolveAsync(
        ReeveDbContext db, string pluginTypeId, PluginManifestPermissions? loadedDeclaration,
        CancellationToken cancellationToken)
    {
        var installed = await ResolveInstalledAsync(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            pluginTypeId, loadedDeclaration ?? PluginManifestPermissions.Empty, new EfPluginReleaseManifests(db), cancellationToken).ConfigureAwait(false);
        if (installed is { } recorded)
            return recorded;

        if (loadedDeclaration is { } declared)
            return (PluginGrant.BundledRepositoryId, declared);

        return await FromCatalogueAsync(db, pluginTypeId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> FromCatalogueAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        var releasesRaw = await db.PluginRepositoryReleases.AsNoTracking()
            .Where(r => !r.IsYanked)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var releases = PluginReleaseOrdering.OrderBySemverDesc(releasesRaw);

        var matches = new List<(Guid RepositoryId, PluginManifestPermissions Requested)>();
        foreach (var release in releases)
        {
            ManifestDocument manifest;
            try { manifest = PluginReleaseManifest.ParseManifest(release.ManifestJson); }
            catch (PluginInstallFailedException) { continue; }
            if (string.Equals(manifest.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
                matches.Add((release.RepositoryId, manifest.Permissions));
        }

        if (matches.Count == 0)
            return (PluginGrant.BundledRepositoryId, PluginManifestPermissions.Empty);

        if (matches.Select(m => m.RepositoryId).Distinct().Count() > 1)
        {
            var grantedRepoIds = Reeve.Domain.Entities.DeploymentGrantPrecedence.Order(
                    await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
                    pluginTypeId)
                .Select(g => g.RepositoryId)
                .ToList();
            foreach (var m in matches)
                if (grantedRepoIds.Contains(m.RepositoryId))
                    return m;
        }

        return matches[0];
    }
}
