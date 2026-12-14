using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RemotePoolInstances(
    IReplicaRosterReader roster,
    IOptions<ClusterOptions> cluster,
    IOwnershipCoordinationMode coordination,
    TimeProvider time,
    Func<IEnumerable<IRemoteRefreshObserver>> observers,
    ILogger<RemotePoolInstances> logger) : BackgroundService
{
    private readonly Lock gate = new();
    private Table? table;
    private HashSet<RemoteKey> forgotten = [];
    private bool unreadable;

    public bool IsKnown => !coordination.IsClustered || Current() is not null;

    public RemoteEntry? EntryOf(Guid instanceId) =>
        Current() is { } held && held.ById.TryGetValue(instanceId, out var entry) && !IsForgotten(entry.Key) ? entry : null;

    public (ReplicaProcess Host, Guid PoolReplicaId)? HostOf(string poolId) =>
        Current() is { } held && held.ByPool.TryGetValue(poolId, out var host) ? host : null;

    public IReadOnlyList<RemoteEntry> Entries() =>
        Current() is { } held ? [.. held.ById.Values.Where(entry => !IsForgotten(entry.Key))] : [];

    public void Forget(RemoteKey key)
    {
        lock (gate)
        {
            forgotten.Add(key);
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ReplicaRoster read;
        try
        {
            read = await roster.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnreadable(exception);
            return;
        }

        var hosts = CountedPoolHosts.Of(read);
        var fresh = new Table(time.GetUtcNow(), EntriesOf(hosts.Values), HostsOf(hosts));
        IReadOnlySet<Guid> started;
        lock (gate)
        {
            started = StartedSince(table, fresh);
            table = fresh;
            forgotten = [.. forgotten.Where(key => fresh.ById.Values.Any(entry => entry.Key == key))];
        }

        LogReadable();
        Notify(Refreshed(read, hosts) with { Started = started });
    }

    private static IReadOnlySet<Guid> StartedSince(Table? previous, Table fresh) =>
        previous is { } held && fresh.ReadAt - held.ReadAt <= ReplicaRosterReader.ReportStaleAfter
            ? fresh.ById.Values.Where(entry => !held.ById.TryGetValue(entry.InstanceId, out var before) || before.Key != entry.Key).Select(entry => entry.InstanceId).ToHashSet()
            : fresh.ById.Keys.ToHashSet();

    private static RemoteRefresh Refreshed(ReplicaRoster read, Dictionary<string, PoolHost> hosts) =>
        new(
            read.Running
                .Select(replicaId => read.Reports.GetValueOrDefault(replicaId)?.ProcessId)
                .OfType<Guid>()
                .ToHashSet(),
            hosts.Where(pair => pair.Value.HostProcessId is not null).ToDictionary(pair => pair.Key, pair => pair.Value.HostProcessId!.Value, StringComparer.Ordinal),
            hosts.Values.Any(host => host.FeedSubscribed));

    private void Notify(RemoteRefresh refresh)
    {
        foreach (var observer in observers())
        {
            try
            {
                observer.OnRefreshed(refresh);
            }
            catch (Exception exception)
            {
                LogObserverFailed(logger, exception, observer.GetType().Name);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!coordination.IsClustered)
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(cluster.Value.StatusReportInterval, time);
            do
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private Table? Current()
    {
        lock (gate)
        {
            return table is { } held && time.GetUtcNow() - held.ReadAt <= ReplicaRosterReader.ReportStaleAfter ? held : null;
        }
    }

    private bool IsForgotten(RemoteKey key)
    {
        lock (gate)
        {
            return forgotten.Contains(key);
        }
    }

    private static Dictionary<string, (ReplicaProcess Host, Guid PoolReplicaId)> HostsOf(Dictionary<string, PoolHost> hosts) =>
        hosts
            .Where(pair => pair.Value.HostProcessId is not null)
            .ToDictionary(
                pair => pair.Key,
                pair => (new ReplicaProcess(pair.Value.HostReplicaId, pair.Value.HostProcessId!.Value), pair.Value.PoolReplicaId),
                StringComparer.Ordinal);

    private static Dictionary<Guid, RemoteEntry> EntriesOf(IEnumerable<PoolHost> hosts) =>
        hosts
            .Where(host => host.HostProcessId is not null)
            .SelectMany(host => host.Instances.Select(instance => EntryOf(host, instance)).OfType<RemoteEntry>())
            .GroupBy(entry => entry.InstanceId)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());

    private static RemoteEntry? EntryOf(PoolHost host, HostedInstanceStatus instance) =>
        instance is { PluginTypeId: { } typeId, Contracts: { } contracts, HttpEndpoints: { } endpoints }
            ? new RemoteEntry(
                instance.InstanceId,
                typeId,
                host.PoolId,
                host.PoolReplicaId,
                new(host.HostReplicaId, host.HostProcessId!.Value),
                instance.Incarnation,
                contracts.ToHashSet(StringComparer.Ordinal),
                instance.DiscoveryProviderType,
                instance.OnboardingKind,
                instance.OnboardingDisplayName,
                instance.PluginVersion,
                endpoints,
                instance.LoadedSha,
                instance.PendingSha)
            : null;

    private void LogUnreadable(Exception exception)
    {
        if (!Interlocked.Exchange(ref unreadable, true))
        {
            LogRosterUnreadable(logger, exception);
        }
        else
        {
            LogRosterStillUnreadable(logger, exception);
        }
    }

    private void LogReadable()
    {
        if (Interlocked.Exchange(ref unreadable, false))
        {
            LogRosterReadable(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cluster roster could not be read; the plugin instances in pools hosted by other replicas keep their last known table until it is too old.")]
    private static partial void LogRosterUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The cluster roster still cannot be read; the plugin instances in pools hosted by other replicas keep their last known table until it is too old.")]
    private static partial void LogRosterStillUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Observer} failed to take the refreshed cluster roster; it sees the next refresh.")]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, string observer);

    [LoggerMessage(Level = LogLevel.Information, Message = "The cluster roster can be read again; the plugin instances in pools hosted by other replicas are known.")]
    private static partial void LogRosterReadable(ILogger logger);

    private sealed record Table(
        DateTimeOffset ReadAt, Dictionary<Guid, RemoteEntry> ById, Dictionary<string, (ReplicaProcess Host, Guid PoolReplicaId)> ByPool);
}
