using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Applications;

public sealed class ApplicationManifestSource(
    IApplicationTypeCatalog catalog,
    ReeveDbContext db,
    ILogger<ApplicationManifestSource> logger) : IWorkloadGroupManifestSource
{
    public const string SourceKey = "application";

    public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
        => Task.FromResult(catalog.Find(groupId) is { } type
            ? new AvailableGroupManifestRead { HighestAvailable = type.Deployment }
            : AvailableGroupManifestRead.Nothing);

    public async Task<GroupManifestRead> GetAtVersionAsync(
        string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
    {
        if (catalog.Find(groupId) is not { } type || string.IsNullOrWhiteSpace(version))
        {
            return GroupManifestRead.Absent;
        }

        if (string.Equals(type.Version, version, StringComparison.Ordinal))
        {
            return new GroupManifestRead(type.Deployment, Refused: false);
        }

        var json = await db.WorkloadApplicationReleases.AsNoTracking()
            .Where(release => release.TypeId == type.TypeId && release.Version == version)
            .Select(release => release.DeploymentJson)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return GroupManifestRead.Absent;
        }

        var deployment = ApplicationTypeCatalog.Parse(json, out var errors);
        if (deployment is not null && errors.Count == 0)
        {
            return new GroupManifestRead(deployment, Refused: false);
        }

        logger.LogWarning(
            "The recorded manifest of application type '{TypeId}' version {Version} is refused by this build "
            + "({ErrorCount} error(s)); its update axes fail closed.",
            LogValue.Safe(type.TypeId), LogValue.Safe(version), errors.Count);
        return GroupManifestRead.Unreadable;
    }
}

public sealed class RoutedWorkloadGroupManifestSource(
    IApplicationTypeCatalog catalog,
    IWorkloadGroupManifestSource applications,
    IWorkloadGroupManifestSource plugins) : IWorkloadGroupManifestSource
{
    public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
        => Pick(groupId).GetAvailableAsync(groupId, cancellationToken);

    public Task<GroupManifestRead> GetAtVersionAsync(
        string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
        => Pick(groupId).GetAtVersionAsync(sourceKey, groupId, version, cancellationToken);

    private IWorkloadGroupManifestSource Pick(string groupId)
        => catalog.Find(groupId) is not null ? applications : plugins;
}
