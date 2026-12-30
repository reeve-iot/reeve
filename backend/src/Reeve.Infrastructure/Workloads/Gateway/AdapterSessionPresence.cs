using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Gateway;

public enum AdapterSessionReading
{
    NotSessionInstance = 0,

    Present,

    Absent,

    Unknown,
}

public interface IAdapterSessionPresence
{
    Task<AdapterSessionReading> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken);

    Task<AdapterSessionReading> ReadRememberedAsync(
        DeploymentState deployment, Guid pluginInstanceId, CancellationToken cancellationToken);

    Task<AdapterSessionRead> ReadRowsAsync(IReadOnlyList<WorkloadInstance> instanceRows, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, AdapterSessionReading>> ReadManyAsync(IReadOnlyCollection<Guid> pluginInstanceIds, CancellationToken cancellationToken);

    Task<DateTimeOffset?> LatestConnectedAtAsync(Guid pluginInstanceId, CancellationToken cancellationToken);

    Task<bool?> DeclaresSessionAsync(string pluginTypeId, string? version, CancellationToken cancellationToken);
}

public sealed record AdapterSessionRead(AdapterSessionReading Reading, IReadOnlyList<WorkloadInstance> SessionRows);

public sealed class AdapterSessionManifestMemo
{
    private readonly ConcurrentDictionary<(string Group, string SourceKey, string Version), IReadOnlySet<string>> _sessionIds = new();

    internal bool TryGet(string group, string sourceKey, string version, out IReadOnlySet<string> ids) =>
        _sessionIds.TryGetValue((group, sourceKey, version), out ids!);

    internal void Remember(string group, string sourceKey, string version, IReadOnlySet<string> ids) =>
        _sessionIds[(group, sourceKey, version)] = ids;
}

public sealed partial class AdapterSessionPresence(
    IWorkloadInstanceRepository instances,
    IWorkloadGroupRepository groups,
    IWorkloadGroupManifestSource manifests,
    IWorkloadSessionRegistry sessions,
    AdapterSessionManifestMemo memo,
    ILogger<AdapterSessionPresence> logger) : IAdapterSessionPresence
{
    public async Task<AdapterSessionReading> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        var rows = await instances.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);
        return (await ReadRowsAsync(rows, cancellationToken).ConfigureAwait(false)).Reading;
    }

    public async Task<AdapterSessionReading> ReadRememberedAsync(
        DeploymentState deployment, Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        var rows = deployment.WorkloadsOf(pluginInstanceId);
        if (rows.Count == 0)
        {
            return AdapterSessionReading.NotSessionInstance;
        }

        var ids = deployment.Group(rows[0].GroupId) is { InstalledVersion: { } version } group
            ? await SessionWorkloadIdsAtAsync(rows[0].GroupId, group.SourceKey, version, cancellationToken).ConfigureAwait(false)
            : null;
        return ids is null
            ? AdapterSessionReading.Unknown
            : await FoldAsync([.. rows.Where(row => ids.Contains(row.WorkloadId)).Select(row => row.Id)], cancellationToken)
                .ConfigureAwait(false);
    }

    public async Task<AdapterSessionRead> ReadRowsAsync(IReadOnlyList<WorkloadInstance> instanceRows, CancellationToken cancellationToken)
    {
        var sessionRows = await SessionRowsAsync(instanceRows, cancellationToken).ConfigureAwait(false);
        if (sessionRows is null)
        {
            return new AdapterSessionRead(AdapterSessionReading.Unknown, []);
        }

        return new AdapterSessionRead(await FoldAsync([.. sessionRows.Select(row => row.Id)], cancellationToken).ConfigureAwait(false), sessionRows);
    }

    public async Task<IReadOnlyDictionary<Guid, AdapterSessionReading>> ReadManyAsync(
        IReadOnlyCollection<Guid> pluginInstanceIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, AdapterSessionReading>();
        if (pluginInstanceIds.Count == 0)
        {
            return result;
        }

        var wanted = pluginInstanceIds.ToHashSet();
        var all = wanted.Count == 1
            ? await instances.ListByPluginInstanceAsync(wanted.First(), cancellationToken).ConfigureAwait(false)
            : await instances.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var rowsByInstance = all
            .Where(row => wanted.Contains(row.GroupInstanceId))
            .GroupBy(row => row.GroupInstanceId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<WorkloadInstance>)group.ToList());
        foreach (var pluginInstanceId in wanted)
        {
            if (!rowsByInstance.TryGetValue(pluginInstanceId, out var rows))
            {
                result[pluginInstanceId] = AdapterSessionReading.NotSessionInstance;
                continue;
            }

            try
            {
                result[pluginInstanceId] = (await ReadRowsAsync(rows, cancellationToken).ConfigureAwait(false)).Reading;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogAdapterSessionReadFailed(logger, exception, pluginInstanceId);
                result[pluginInstanceId] = AdapterSessionReading.Unknown;
            }
        }

        return result;
    }

    private async Task<AdapterSessionReading> FoldAsync(IReadOnlyList<Guid> sessionRowIds, CancellationToken cancellationToken)
    {
        var sawUnknown = false;
        foreach (var rowId in sessionRowIds)
        {
            switch (await sessions.LocateAsync(rowId, cancellationToken).ConfigureAwait(false))
            {
                case AdapterSessionLocation.Here:
                case AdapterSessionLocation.At:
                    return AdapterSessionReading.Present;
                case AdapterSessionLocation.NotKnownYet:
                    sawUnknown = true;
                    break;
            }
        }

        if (sessionRowIds.Count == 0)
        {
            return AdapterSessionReading.NotSessionInstance;
        }

        return sawUnknown ? AdapterSessionReading.Unknown : AdapterSessionReading.Absent;
    }

    public async Task<DateTimeOffset?> LatestConnectedAtAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        DateTimeOffset? latest = null;
        var rows = await instances.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);
        foreach (var row in await SessionRowsAsync(rows, cancellationToken).ConfigureAwait(false) ?? [])
        {
            var session = await sessions.GetSessionAsync(row.Id, cancellationToken).ConfigureAwait(false);
            if (session is not null && (latest is null || session.ConnectedAtUtc > latest))
            {
                latest = session.ConnectedAtUtc;
            }
        }

        return latest;
    }

    private async Task<IReadOnlyList<WorkloadInstance>?> SessionRowsAsync(IReadOnlyList<WorkloadInstance> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var sessionWorkloadIds = await InstalledSessionWorkloadIdsAsync(rows[0].GroupId, cancellationToken).ConfigureAwait(false);
        if (sessionWorkloadIds is null)
        {
            LogManifestUnreadable(logger, rows[0].GroupId);
            return null;
        }

        return rows.Where(row => sessionWorkloadIds.Contains(row.WorkloadId)).ToList();
    }

    public async Task<bool?> DeclaresSessionAsync(string pluginTypeId, string? version, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var row = await groups.GetAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        var ids = await SessionWorkloadIdsAtAsync(pluginTypeId, row?.SourceKey ?? string.Empty, version, cancellationToken)
            .ConfigureAwait(false);
        return ids is null ? null : ids.Count > 0;
    }

    private async Task<IReadOnlySet<string>?> InstalledSessionWorkloadIdsAsync(string groupId, CancellationToken cancellationToken)
    {
        var available = await manifests.GetAvailableAsync(groupId, cancellationToken).ConfigureAwait(false);
        if (available.HighestAvailable is null)
        {
            return null;
        }

        var row = await groups.GetAsync(groupId, cancellationToken).ConfigureAwait(false);
        return row?.InstalledVersion is not { } version
            ? null
            : await SessionWorkloadIdsAtAsync(groupId, row.SourceKey, version, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlySet<string>?> SessionWorkloadIdsAtAsync(
        string groupId, string sourceKey, string version, CancellationToken cancellationToken)
    {
        if (memo.TryGet(groupId, sourceKey, version, out var known))
        {
            return known;
        }

        var read = await manifests.GetAtVersionAsync(sourceKey, groupId, version, cancellationToken).ConfigureAwait(false);
        if (read.Manifest is null)
        {
            return null;
        }

        var ids = SessionIds(read.Manifest);
        memo.Remember(groupId, sourceKey, version, ids);
        return ids;
    }

    private static HashSet<string> SessionIds(DeploymentManifest manifest) =>
        manifest.Workloads
            .Where(workload => workload.Health.Mode == ReeveHealthModes.AdapterSession)
            .Select(workload => workload.Id)
            .ToHashSet(StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The adapter session of plugin instance {InstanceId} could not be read.")]
    private static partial void LogAdapterSessionReadFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The installed manifest of module {GroupId} cannot be read; its session reads as unknown.")]
    private static partial void LogManifestUnreadable(ILogger logger, string groupId);
}
