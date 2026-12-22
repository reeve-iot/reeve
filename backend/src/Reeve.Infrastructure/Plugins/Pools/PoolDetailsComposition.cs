using System.Security.Cryptography;
using System.Text;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster.Fleet;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolDetailsComposition
{
    public static PluginPoolDetailsView Compose(PluginPoolView pool, MembershipTableData? table, DateTime now, PoolRuntime runtime)
    {
        var listed = table is null ? null : ReplicasOf(table, now, pool.Replicas);
        var observed = runtime.Observed?.Instances.ToDictionary(instance => instance.InstanceId);
        var instances = pool.Types
            .SelectMany(type => type.Instances.Select(instance => InstanceOf(
                type.PluginTypeId,
                instance,
                observed?.GetValueOrDefault(instance.InstanceId),
                listed is null ? null : ReplicaKeyOf(listed, runtime.Activations?.GetValueOrDefault(instance.InstanceId)))))
            .ToList();
        return new PluginPoolDetailsView(
            pool,
            listed?.Select(replica => replica.View).ToList(),
            instances,
            runtime.Observed is not null,
            listed is not null && runtime.Activations is not null);
    }

    public static string KeyOf(SiloAddress silo) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(silo.ToParsableString()))[..8]);

    private static List<(SiloAddress Silo, PluginPoolReplicaView View)> ReplicasOf(MembershipTableData table, DateTime now, int wanted)
    {
        var members = table.Members.Select(member => member.Item1).Where(entry => entry.Status != SiloStatus.None).ToList();
        var live = members
            .Where(entry => entry.Status != SiloStatus.Dead)
            .Select(entry => ReplicaOf(entry, now))
            .OrderBy(replica => replica.View.HostName, StringComparer.Ordinal)
            .ThenBy(replica => replica.View.StartedAt)
            .ThenBy(replica => replica.View.Key, StringComparer.Ordinal)
            .ToList();
        var dead = members
            .Where(entry => entry.Status == SiloStatus.Dead)
            .Select(entry => ReplicaOf(entry, now))
            .OrderByDescending(replica => replica.View.LastSeenAt)
            .ThenBy(replica => replica.View.Key, StringComparer.Ordinal)
            .Take(Math.Max(0, wanted - live.Count));
        return [.. live, .. dead];
    }

    private static (SiloAddress Silo, PluginPoolReplicaView View) ReplicaOf(MembershipEntry entry, DateTime now) =>
        (entry.SiloAddress, new PluginPoolReplicaView(
            KeyOf(entry.SiloAddress),
            entry.HostName,
            ReplicaStateOf(entry, now),
            PoolSiloName.BuildOf(entry.SiloName),
            Utc(entry.StartTime),
            Utc(entry.IAmAliveTime > entry.StartTime ? entry.IAmAliveTime : entry.StartTime)));

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    private static PluginPoolReplicaState ReplicaStateOf(MembershipEntry entry, DateTime now) => entry.Status switch
    {
        SiloStatus.Active => PoolSiloLiveness.IsAlive(entry, now) ? PluginPoolReplicaState.Active : PluginPoolReplicaState.NotResponding,
        SiloStatus.Created or SiloStatus.Joining => PluginPoolReplicaState.Joining,
        SiloStatus.ShuttingDown or SiloStatus.Stopping => PluginPoolReplicaState.Stopping,
        SiloStatus.Dead => PluginPoolReplicaState.Dead,
        _ => throw new InvalidOperationException($"The silo status {entry.Status} is not a known case."),
    };

    private static string? ReplicaKeyOf(
        List<(SiloAddress Silo, PluginPoolReplicaView View)> listed, IReadOnlyList<SiloAddress>? reported) =>
        reported is null
            ? null
            : listed
                .Where(replica => reported.Contains(replica.Silo))
                .OrderBy(replica => replica.View.State)
                .ThenBy(replica => replica.View.Key, StringComparer.Ordinal)
                .Select(replica => replica.View.Key)
                .FirstOrDefault();

    private static PluginPoolDetailInstanceView InstanceOf(
        string pluginTypeId, PluginPoolInstanceView instance, ObservedInstance? observed, string? replicaKey)
    {
        var state = observed?.State;
        var health = (state as InstanceState.Running)?.Health;
        var fault = (state as InstanceState.Failed)?.Fault;
        return new PluginPoolDetailInstanceView(
            instance.InstanceId,
            instance.Name,
            pluginTypeId,
            instance.Enabled,
            state is null ? null : InstanceStateOf(state),
            health?.Status.ToString(),
            ReplicaReportBuilder.Truncate(health?.Message),
            fault?.Code,
            ReplicaReportBuilder.Truncate(fault?.Message),
            replicaKey,
            observed?.Failures?.Count,
            observed?.Failures?.NextStartAt);
    }

    private static PluginPoolInstanceState InstanceStateOf(InstanceState state) => state switch
    {
        InstanceState.Starting => PluginPoolInstanceState.Starting,
        InstanceState.Running => PluginPoolInstanceState.Running,
        InstanceState.Failed => PluginPoolInstanceState.Failed,
        InstanceState.Stopping => PluginPoolInstanceState.Stopping,
        InstanceState.Stopped => PluginPoolInstanceState.Stopped,
        _ => throw new InvalidOperationException($"The instance state {state.GetType().Name} is not a known case."),
    };
}
