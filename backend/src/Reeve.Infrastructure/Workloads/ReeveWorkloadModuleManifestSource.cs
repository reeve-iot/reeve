using Microsoft.Extensions.Logging;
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
    IPluginInstallationRecords installations,
    WorkloadManifestParseMemo parseMemo,
    ILogger<ReeveWorkloadModuleManifestSource> logger) : IWorkloadGroupManifestSource
{
    public async Task<AvailableGroupManifestRead> GetAvailableAsync(
        string groupId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return AvailableGroupManifestRead.Nothing;
        }

        var manifest = ManifestOf(await InstalledAsync(groupId, cancellationToken).ConfigureAwait(false));
        return new AvailableGroupManifestRead
        {
            HighestAvailable = manifest?.Deployment,
            Refused = manifest?.DeploymentErrors is { Count: > 0 },
        };
    }

    public async Task<GroupManifestRead> GetAtVersionAsync(
        string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(version))
        {
            return GroupManifestRead.Absent;
        }

        var repositoryId = Guid.TryParse(sourceKey, out var parsed) ? parsed : Guid.Empty;

        var fromInstallation = FromInstallation(
            await InstalledAsync(groupId, cancellationToken).ConfigureAwait(false), version, repositoryId);
        if (fromInstallation.Manifest is not null)
        {
            parseMemo.ForgetRelease(repositoryId, version);
            return fromInstallation;
        }

        var fromDb = await FromReleasesAsync(repositoryId, version, cancellationToken).ConfigureAwait(false);
        if (fromDb.Manifest is not null)
        {
            return fromDb;
        }

        return fromInstallation.Refused || fromDb.Refused ? GroupManifestRead.Unreadable : GroupManifestRead.Absent;
    }

    private async Task<PluginInstallation?> InstalledAsync(string moduleId, CancellationToken cancellationToken) =>
        PluginInstallationPrecedence.Pick(await installations.ReadAllAsync(cancellationToken).ConfigureAwait(false), moduleId);

    private static InstalledPluginManifest? ManifestOf(PluginInstallation? installation) =>
        installation?.ArtifactManifestJson is { } manifestJson ? InstalledPluginManifest.TryParse(manifestJson) : null;

    private GroupManifestRead FromInstallation(PluginInstallation? installation, string version, Guid repositoryId)
    {
        if (installation is null
            || !string.Equals(installation.InstalledVersion, version, StringComparison.Ordinal)
            || (repositoryId != Guid.Empty && installation.RepositoryId != repositoryId))
        {
            return GroupManifestRead.Absent;
        }

        var manifest = ManifestOf(installation);
        if (manifest?.Deployment is { } deployment)
        {
            return new GroupManifestRead(deployment, Refused: false);
        }

        if (manifest?.DeploymentErrors is not { Count: > 0 })
        {
            return GroupManifestRead.Absent;
        }

        logger.LogWarning(
            "The installed manifest of module '{ModuleId}' version {Version} declares a deployment this build "
            + "refuses; its update axes will fail closed until the module is re-published.",
            LogValue.Safe(installation.PluginTypeId), LogValue.Safe(version));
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
}
