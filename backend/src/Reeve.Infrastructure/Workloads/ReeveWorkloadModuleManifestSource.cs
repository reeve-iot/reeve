using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Common;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Core;

namespace Reeve.Infrastructure.Workloads;

public sealed class ReeveWorkloadModuleManifestSource(
    IPluginReleaseManifests releaseManifests,
    PluginRegistry pluginRegistry,
    IOptions<PluginsOptions> pluginsOptions,
    InstalledPluginManifestCache manifestCache,
    WorkloadManifestParseMemo parseMemo,
    ILogger<ReeveWorkloadModuleManifestSource> logger) : IWorkloadGroupManifestSource
{
    private readonly IReadOnlyList<string> pluginRoots = ResolveRoots(pluginsOptions.Value);

    public Task<AvailableGroupManifestRead> GetAvailableAsync(
        string moduleId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            return Task.FromResult(AvailableGroupManifestRead.Nothing);
        }

        var onDisk = ScanFor(moduleId);
        var candidates = onDisk
            .Where(manifest => manifest.Deployment is not null)
            .OrderByDescending(manifest => manifest.Version, Comparer<string?>.Create(PluginLoader.CompareInstalledVersions))
            .ThenByDescending(manifest => manifest.DirectoryPath, StringComparer.Ordinal)
            .ToList();

        return Task.FromResult(new AvailableGroupManifestRead
        {
            HighestAvailable = candidates.Count == 0 ? null : candidates[0].Deployment,
            Bundled = parseMemo.Bundled(moduleId, pluginRegistry.Find(moduleId)?.DeploymentManifestJson),
            Refused = onDisk.Exists(manifest => manifest.DeploymentErrors is { Count: > 0 }),
        });
    }

    public async Task<GroupManifestRead> GetAtVersionAsync(
        string sourceKey, string moduleId, string version, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(moduleId) || string.IsNullOrWhiteSpace(version))
        {
            return GroupManifestRead.Absent;
        }

        var repositoryId = Guid.TryParse(sourceKey, out var parsed) ? parsed : Guid.Empty;

        var fromDisk = OnDisk(moduleId, version);
        if (fromDisk.Manifest is not null)
        {
            parseMemo.ForgetRelease(repositoryId, version);
            return fromDisk;
        }

        var fromDb = await FromReleasesAsync(repositoryId, version, cancellationToken).ConfigureAwait(false);
        if (fromDb.Manifest is not null)
        {
            return fromDb;
        }

        return fromDisk.Refused || fromDb.Refused ? GroupManifestRead.Unreadable : GroupManifestRead.Absent;
    }

    private GroupManifestRead OnDisk(string moduleId, string version)
    {
        var ofThisType = ScanFor(moduleId);

        foreach (var match in ofThisType.Where(manifest => string.Equals(manifest.Version, version, StringComparison.Ordinal)))
        {
            if (match.Deployment is not null)
            {
                return new GroupManifestRead(match.Deployment, Refused: false);
            }
        }

        if (!ofThisType.Exists(manifest =>
                PluginLoader.CompareInstalledVersions(manifest.Version, version) == 0
                && manifest.DeploymentErrors is { Count: > 0 }))
        {
            return GroupManifestRead.Absent;
        }

        logger.LogWarning(
            "On-disk manifest for module '{ModuleId}' version {Version} declares a deployment this build "
            + "refuses; its update axes will fail closed until the module is re-published.",
            LogValue.Safe(moduleId), LogValue.Safe(version));
        return GroupManifestRead.Unreadable;
    }

    private async Task<GroupManifestRead> FromReleasesAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var manifestJson = await releaseManifests.ReadManifestJsonAsync(repositoryId, version, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            parseMemo.ForgetRelease(repositoryId, version);
            return GroupManifestRead.Absent;
        }

        var parse = parseMemo.Release(repositoryId, version, manifestJson);
        switch (parse.Outcome)
        {
            case WorkloadManifestParseMemo.ReleaseOutcome.Declared:
                return new GroupManifestRead(parse.Manifest, Refused: false);
            case WorkloadManifestParseMemo.ReleaseOutcome.Refused:
                logger.LogWarning(
                    "Release manifest for repository {RepositoryId} version {Version} declares a deployment this "
                    + "build refuses ({ErrorCount} error(s)); its update axes will fail closed.",
                    repositoryId, LogValue.Safe(version), parse.ErrorCount);
                return GroupManifestRead.Unreadable;
            case WorkloadManifestParseMemo.ReleaseOutcome.Unparseable:
                logger.LogWarning(parse.Failure,
                    "Release manifest for repository {RepositoryId} version {Version} was unparseable; treating as refused.",
                    repositoryId, LogValue.Safe(version));
                return GroupManifestRead.Unreadable;
            default:
                return GroupManifestRead.Absent;
        }
    }

    private List<InstalledPluginManifest> ScanFor(string moduleId)
        => pluginRoots
            .SelectMany(root => manifestCache.ScanInstallRoot(root))
            .Where(manifest => manifest.PluginTypeId.Equals(moduleId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static IReadOnlyList<string> ResolveRoots(PluginsOptions options)
    {
        string Resolve(string dir) => Path.IsPathRooted(dir) ? dir : Path.Combine(AppContext.BaseDirectory, dir);

        var bundled = string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory;
        var roots = new List<string> { Resolve(bundled) };
        if (!string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
        {
            roots.Add(Resolve(options.CustomPluginsDirectory!));
        }

        return roots;
    }
}
