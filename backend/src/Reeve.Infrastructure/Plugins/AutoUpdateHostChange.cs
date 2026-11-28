using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class AutoUpdateHostChange
{
    internal static PluginUpdateAnomaly? Judge(
        string pluginTypeId,
        PluginManifestPermissions? installed,
        IReadOnlyCollection<string> grantedHosts,
        IReadOnlyCollection<string> candidateHosts,
        ILogger logger)
    {
        var baseline = Baseline(pluginTypeId, installed, grantedHosts, logger);
        return Added(candidateHosts, baseline).Count == 0
            ? null
            : new PluginUpdateAnomaly(PluginAnomalyCodes.HostsChanged, PluginAnomalySeverity.Warning,
                baseline.Count == 0 ? null : string.Join(",", baseline), string.Join(",", candidateHosts));
    }

    internal static IReadOnlyList<string> ApprovedHosts(
        string pluginTypeId,
        PluginManifestPermissions? installed,
        IReadOnlyCollection<string> grantedHosts,
        IReadOnlyCollection<string> candidateHosts,
        ILogger logger)
    {
        var baseline = Baseline(pluginTypeId, installed, grantedHosts, logger);
        return grantedHosts.Concat(Added(candidateHosts, baseline))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static IReadOnlyList<string>? RequestedHosts(string? manifestJson, ILogger logger)
        => RequestedPermissions(manifestJson, logger)?.Hosts;

    internal static PluginManifestPermissions? RequestedPermissions(string? manifestJson, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(manifestJson)) return null;
        try
        {
            return PluginRepositoryService.ParseManifest(manifestJson, logger).Permissions;
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    internal static async Task<PluginManifestPermissions?> InstalledRequestAsync(
        ReeveDbContext db,
        PluginInstallation? installation,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (installation is null) return null;
        if (RequestedPermissions(installation.ArtifactManifestJson, logger) is { } snapshot) return snapshot;
        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == installation.RepositoryId
                && r.Version == installation.InstalledVersion, cancellationToken);
        return RequestedPermissions(release?.ManifestJson, logger);
    }

    private static IReadOnlyCollection<string> Baseline(
        string pluginTypeId,
        PluginManifestPermissions? installed,
        IReadOnlyCollection<string> grantedHosts,
        ILogger logger)
    {
        if (installed is not null) return installed.Hosts;

        logger.LogWarning(
            "Plugin auto-update: no readable manifest of the installed {PluginTypeId} release; hosts are compared with the current grant",
            pluginTypeId);
        return grantedHosts;
    }

    private static IReadOnlyList<string> Added(IReadOnlyCollection<string> candidateHosts, IReadOnlyCollection<string> baseline)
    {
        var known = new HashSet<string>(baseline.Select(h => h.Trim()), StringComparer.OrdinalIgnoreCase);
        return candidateHosts
            .Select(h => h.Trim())
            .Where(h => h.Length > 0 && !known.Contains(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
