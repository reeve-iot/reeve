using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal static class VirtualDevicesRelease
{
    public const string PluginTypeId = "virtual-devices";

    public static Task<Domain.Entities.PluginInstance?> FindInstanceAsync(ReeveDbContext dbContext, CancellationToken cancellationToken) =>
        dbContext.PluginInstances
            .AsNoTracking()
            .Where(p => p.PluginTypeId == PluginTypeId)
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public static async Task<Domain.Entities.PluginInstallation?> FindInstallationAsync(
        ReeveDbContext dbContext, CancellationToken cancellationToken)
    {
        var installations = await dbContext.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        return Domain.Entities.PluginInstallationPrecedence.Pick(installations, PluginTypeId);
    }

    public static Task<Guid> FindInstallingAdministratorAsync(ReeveDbContext dbContext, CancellationToken cancellationToken) =>
        dbContext.Users
            .Where(u => u.IsBuiltInAdministrator)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public static Task<Guid> FindOfficialIndexAsync(
        ReeveDbContext dbContext, IFeatureConfig<IndexesConfig> indexes, CancellationToken cancellationToken) =>
        indexes.IsManaged
            ? Task.FromResult(indexes.TryGet()?.EnabledByPriority()
                .FirstOrDefault(i => i.Url.Contains("reeve-index"))?.Id ?? Guid.Empty)
            : dbContext.ResourceIndexes
                .Where(i => i.Url.Contains("reeve-index"))
                .OrderByDescending(i => dbContext.PluginRepositories.Any(r => r.OwnerIndexId == i.Id))
                .Select(i => i.Id)
                .FirstOrDefaultAsync(cancellationToken);

    public static async Task<LatestLoadable> FindLatestAsync(
        ReeveDbContext dbContext, Guid officialIndexId, Func<Domain.Entities.PluginRepositoryRelease, string?> hostRefusal,
        CancellationToken cancellationToken)
    {
        var repoIds = await dbContext.PluginRepositories
            .Where(r => r.OwnerIndexId == officialIndexId && r.IsEnabled)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);
        if (repoIds.Count == 0)
        {
            return LatestLoadable.NotAdvertised;
        }

        var releases = await dbContext.PluginRepositoryReleases
            .Where(r => repoIds.Contains(r.RepositoryId) && !r.IsYanked)
            .ToListAsync(cancellationToken);

        return PickLatestLoadable(releases, hostRefusal);
    }

    internal static LatestLoadable PickLatestLoadable(
        IEnumerable<Domain.Entities.PluginRepositoryRelease> releases, Func<Domain.Entities.PluginRepositoryRelease, string?> hostRefusal)
    {
        var repository = releases
            .GroupBy(r => r.RepositoryId)
            .FirstOrDefault(g => PluginReleaseOrdering.PickLatest(g) is { } latest
                && string.Equals(ReadPluginTypeId(latest.ManifestJson), PluginTypeId, StringComparison.Ordinal));
        if (repository is null)
        {
            return LatestLoadable.NotAdvertised;
        }

        foreach (var release in PluginReleaseOrdering.OrderStableFirst(repository))
        {
            if (hostRefusal(release) is null)
            {
                return new LatestLoadable(release.RepositoryId, release.Version, null);
            }
        }

        return new LatestLoadable(repository.Key, null, hostRefusal(PluginReleaseOrdering.PickLatest(repository)!));
    }

    internal sealed record LatestLoadable(Guid? RepositoryId, string? Version, string? Refusal)
    {
        public static LatestLoadable NotAdvertised { get; } = new(null, null, null);
    }

    public static string? HostRefusal(
        Domain.Entities.PluginRepositoryRelease release,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) =>
        PluginReleaseManifest.HostRefusal(release.ManifestJson, PluginTypeId, release.Version, hostRuntime,
            unattended: true)?.Detail;

    public static string? DescribeUnhealthyWorkloads(IEnumerable<WorkloadInstance> workloads)
    {
        var states = workloads
            .Where(w => w.State != WorkloadInstanceState.Healthy)
            .Select(w => string.IsNullOrWhiteSpace(w.StateMessage)
                ? $"{w.WorkloadId} is {w.State} ({w.StateReason})"
                : $"{w.WorkloadId} is {w.State} ({w.StateReason}): {w.StateMessage}")
            .ToList();
        return states.Count == 0 ? null : string.Join("; ", states);
    }

    private static string? ReadPluginTypeId(string manifestJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifestJson);
            return doc.RootElement.TryGetProperty("pluginTypeId", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
