using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.ClusterHost.Automations;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class ClusterAcceptanceFactory : ReeveApiFactory, IAsyncLifetime, IClusterTestServices
{
    internal const int ReplicaCount = 4;

    private static readonly TimeSpan FleetServing = TimeSpan.FromMinutes(3);

    private readonly SemaphoreSlim peersLock = new(1, 1);
    private readonly string pluginRoots = Path.Combine(Path.GetTempPath(), $"reeve-cluster-plugins-{Guid.NewGuid():N}");
    private readonly List<FencedReplica> live = [];
    private readonly Dictionary<FencedReplica, DatabaseLink> links = [];
    private readonly Dictionary<FencedReplica, RedisLink> redisLinks = [];
    private readonly List<Func<Task>> restores = [];
    private (FencedReplica B, FencedReplica C)? peers;
    private DatabaseLink? linkOfA;
    private string? pluginDirectoryOfA;
    private RedisLink? redisLink;

    protected override bool WaitsUntilServingOnStart => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        UnitKinds.NeverRebalance(builder);
        builder.UseSetting("Cluster:ReconcileTimeout", "00:00:05");
        builder.UseSetting("Cluster:LeaseTtl", "00:00:45");
        builder.UseSetting("Cluster:RejoinBackoff", "00:00:30");
        builder.UseSetting("Cluster:RetentionInterval", "1.00:00:00");
        builder.UseSetting("Workflow:Engine:ReplicaId", $"acc-a-{Guid.NewGuid():N}");
        builder.UseSetting("Workloads:PluginRoll:NudgeRetrySeconds", "1");
        builder.UseSetting("Plugins:CustomPluginsDirectory", pluginDirectoryOfA ??= NewPluginDirectory("a"));
        linkOfA ??= new DatabaseLink(PostgresConnectionString);
        builder.UseSetting("ConnectionStrings:PrimaryDatabase", linkOfA.ConnectionString);
        builder.UseSetting("Redis:ConnectionString", FleetRedisLink.ConnectionString);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<Reeve.Infrastructure.BackendCluster.IBackendSilos>(
                provider => new ClusterStatusSilos(provider.GetRequiredService<Reeve.Cluster.IClusterStatus>()));
            ReconcilerFaults.Install(services);
            Mutexes.Install(services);
            ArmedTriggers.Install(services);
            CapturedWarnings.Install(services);
            ViewerSlots.Install(services);
            FenceSteps.Install(services);
            services.AddSingleton<ITriggerPluginFactory>(new RecordingTriggerFactory());
            services.AddSingleton(Journal);
            services.AddReeveTenureUnit<AcceptanceProbeUnit>(UnitJournal.Kind, SafeModeCapability.Anywhere);
        });
    }

    internal UnitJournal Journal { get; } = new();

    internal MutexJournal Mutexes { get; } = new();

    internal ViewerSlotJournal ViewerSlots { get; } = new();

    internal IReadOnlyList<IServiceProvider> Hosts
    {
        get
        {
            lock (live)
            {
                return [Services, .. live.Select(replica => replica.Services)];
            }
        }
    }

    internal TimeSpan AckTimeout => Services.GetRequiredService<IOptions<ClusterOptions>>().Value.AckTimeout;

    protected override bool KeepsPoolAuthorityAcrossResets => true;

    internal async Task<FencedReplica> StartReplicaAsync(
        string name, Action<IServiceCollection>? services = null, IReadOnlyDictionary<string, string>? settings = null,
        bool linkRedis = false, string? replicaId = null)
    {
        var link = new DatabaseLink(PostgresConnectionString);
        var redisLink = linkRedis ? RedisLinkTo(FleetRedisLink.ConnectionString) : null;
        var merged = new Dictionary<string, string>
        {
            ["Cluster:RejoinBackoff"] = "00:00:30",
            ["ConnectionStrings:PrimaryDatabase"] = link.ConnectionString,
            ["Plugins:CustomPluginsDirectory"] = NewPluginDirectory(name),
        };
        if (redisLink is not null)
        {
            merged["Redis:ConnectionString"] = redisLink.ConnectionString;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            merged[key] = value;
        }

        FencedReplica replica;
        try
        {
            replica = await FencedReplica.StartServingAsync(this, services, merged, name, replicaId);
        }
        catch
        {
            await link.DisposeAsync();
            if (redisLink is not null)
            {
                await redisLink.DisposeAsync();
            }

            throw;
        }

        lock (live)
        {
            live.Add(replica);
            links[replica] = link;
            if (redisLink is not null)
            {
                redisLinks[replica] = redisLink;
            }
        }

        return replica;
    }

    internal async Task StopReplicaAsync(FencedReplica replica)
    {
        DatabaseLink? link;
        RedisLink? redisLink;
        lock (live)
        {
            live.Remove(replica);
            links.Remove(replica, out link);
            redisLinks.Remove(replica, out redisLink);
        }

        redisLink?.Restore();
        try
        {
            await replica.DisposeAsync();
        }
        finally
        {
            if (link is not null)
            {
                await link.DisposeAsync();
            }

            if (redisLink is not null)
            {
                await redisLink.DisposeAsync();
            }
        }
    }

    internal FencedReplica? ReplicaOf(IServiceProvider host)
    {
        lock (live)
        {
            return live.SingleOrDefault(replica => replica.Services == host);
        }
    }

    internal void Kill(IServiceProvider host) => LinkOf(host).Cut();

    internal void Reconnect(IServiceProvider host) => LinkOf(host).Restore();

    internal void CutRedis(IServiceProvider host)
    {
        lock (live)
        {
            redisLinks.Single(entry => entry.Key.Services == host).Value.Cut();
        }
    }

    internal void RestoreRedis(IServiceProvider host)
    {
        lock (live)
        {
            redisLinks.Single(entry => entry.Key.Services == host).Value.Restore();
        }
    }

    internal async Task CutRedisAsync()
    {
        (redisLink ?? throw new InvalidOperationException("A has not started, so the fleet has no Redis link.")).Cut();
        foreach (var host in Hosts)
        {
            var redis = host.GetRequiredService<IConnectionMultiplexer>();
            await Waits.UntilAsync(() => !redis.IsConnected, "every host's Redis client sees the cut", TimeSpan.FromSeconds(30));
        }
    }

    internal static ArmedTriggers ArmedOf(IServiceProvider host) => host.GetRequiredService<ArmedTriggers>();

    internal static CapturedWarnings WarningsOf(IServiceProvider host) => host.GetRequiredService<CapturedWarnings>();

    internal async Task RetireAsync(FencedReplica replica)
    {
        await peersLock.WaitAsync();
        try
        {
            await StopReplicaAsync(replica);
            if (peers is { } pair && ReferenceEquals(pair.B, replica))
            {
                peers = (await StartReplicaAsync("acc-b", RecordHelperEvaluations), pair.C);
            }
            else if (peers is { } other && ReferenceEquals(other.C, replica))
            {
                peers = (other.B, await StartReplicaAsync("acc-c", RecordHelperEvaluations));
            }
        }
        finally
        {
            peersLock.Release();
        }
    }

    internal async Task StallFenceAsync(IServiceProvider holder)
    {
        var (b, _) = await PeersAsync();
        var writerHost = holder == Services ? b.Services : Services;
        var stored = PinnedRead.Read<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(writerHost, MediaPlaneReconciler.Type, state => state);
        FaultsOf(holder).Fail(MediaPlaneReconciler.Type);
        using var own = holder == Services ? null : CreateClient();
        var writer = own ?? b.Client;
        var (write, elapsed) = await AcceptanceSupport.TimedAsync(() => writer.PutAsJsonAsync(
            "api/admin/media-plane/switches",
            new UpdateMediaPlaneSwitchesRequest(!stored.WebRtc, stored.Fmp4, stored.Transcoding, stored.ForceTranscode)));
        using (write)
        {
            await AcceptanceSupport.AssertAcknowledgedAsync(this, write, elapsed);
        }

        await ReplicaPhases.WaitUntilNotAsync(holder, ReplicaPhase.Serving, FleetServing);
    }

    internal async Task<FencedReplica> StoppableHolderAsync(string kind)
    {
        var holder = await UnitKinds.WaitForHolderAsync(Hosts, kind);
        if (holder == Services)
        {
            await StallFenceAsync(holder);
            holder = await UnitKinds.WaitForHolderAsync(Hosts.Where(host => host != Services).ToArray(), kind);
            FaultsOf(Services).ClearAll();
            await ReplicaPhases.WaitForPhaseAsync(Services, ReplicaPhase.Serving, FleetServing);
        }

        return ReplicaOf(holder) ?? throw new InvalidOperationException($"{kind} is still held by the factory's own host.");
    }

    private DatabaseLink LinkOf(IServiceProvider host)
    {
        if (host == Services)
        {
            return linkOfA ?? throw new InvalidOperationException("A has not started, so it has no link.");
        }

        lock (live)
        {
            return links.Single(entry => entry.Key.Services == host).Value;
        }
    }

    internal async Task<(FencedReplica B, FencedReplica C)> PeersAsync()
    {
        await peersLock.WaitAsync();
        try
        {
            if (peers is null)
            {
                var b = await StartReplicaAsync("acc-b", RecordHelperEvaluations);
                var c = await StartReplicaAsync("acc-c", RecordHelperEvaluations);
                peers = (b, c);
            }

            return peers.Value;
        }
        finally
        {
            peersLock.Release();
        }
    }

    internal static ReconcilerFaults FaultsOf(IServiceProvider host) => host.GetRequiredService<ReconcilerFaults>();

    internal static RecordingTriggerFactory TriggersOf(IServiceProvider host) =>
        host.GetServices<ITriggerPluginFactory>().OfType<RecordingTriggerFactory>().Single();

    internal void ArmEverywhere(string aggregateType)
    {
        foreach (var host in Hosts)
        {
            FaultsOf(host).Fail(aggregateType);
        }
    }

    internal void DisarmAll()
    {
        foreach (var host in Hosts)
        {
            FaultsOf(host).ClearAll();
        }
    }

    internal void OnRestore(Func<Task> undo)
    {
        lock (restores)
        {
            restores.Add(undo);
        }
    }

    internal async Task RestoreFleetAsync(Exception? historyFailure = null)
    {
        try
        {
            Func<Task>[] undos;
            lock (restores)
            {
                undos = [.. restores];
                restores.Clear();
            }

            ReconnectAll();
            DisarmAll();
            foreach (var undo in undos)
            {
                await undo();
            }

            await AssertAllServingAsync(FleetServing);
            await AssertRedisAnswersAsync(FleetServing);
        }
        catch (Exception restoreFailure) when (historyFailure is not null)
        {
            throw new AggregateException("The fleet did not restore after the history failed.", historyFailure, restoreFailure);
        }
    }

    private void ReconnectAll()
    {
        redisLink?.Restore();
        linkOfA?.Restore();
        lock (live)
        {
            foreach (var link in links.Values)
            {
                link.Restore();
            }

            foreach (var link in redisLinks.Values)
            {
                link.Restore();
            }
        }
    }

    internal async Task AssertAllServingAsync(TimeSpan bound)
    {
        var hosts = Hosts;
        for (var i = 0; i < hosts.Count; i++)
        {
            await ReplicaPhases.WaitForPhaseAsync(hosts[i], ReplicaPhase.Serving, bound);
        }
    }

    private async Task AssertRedisAnswersAsync(TimeSpan bound)
    {
        foreach (var host in Hosts)
        {
            var redis = host.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
            await Waits.UntilAsync(
                async () =>
                {
                    try
                    {
                        await redis.PingAsync();
                        return true;
                    }
                    // A command queued while the multiplexer reconnects fails with RedisTimeoutException, a
                    // TimeoutException rather than a RedisException: it has not answered yet, so ask again.
                    catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
                    {
                        return false;
                    }
                },
                "every host reaches Redis again",
                bound);
        }
    }

    private RedisLink FleetRedisLink => redisLink ??= RedisLinkTo(RedisConnectionString);

    private static RedisLink RedisLinkTo(string connectionString) =>
        ConfigurationOptions.Parse(connectionString).EndPoints.Single() switch
        {
            DnsEndPoint dns => new RedisLink(dns.Host, dns.Port),
            IPEndPoint ip => new RedisLink(ip.Address.ToString(), ip.Port),
            var other => throw new InvalidOperationException($"The Redis endpoint {other} is neither a name nor an address."),
        };

    internal void AssertStillServing()
    {
        var hosts = Hosts;
        for (var i = 0; i < hosts.Count; i++)
        {
            ReplicaPhases.PhaseOf(hosts[i]).Should().Be(ReplicaPhase.Serving, $"host {i} must not have fenced during the history");
        }
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        FencedReplica[] hosts;
        lock (live)
        {
            hosts = [.. live];
            live.Clear();
        }

        TcpLink[] replicaLinks;
        lock (live)
        {
            replicaLinks = [.. links.Values, .. redisLinks.Values];
            links.Clear();
            redisLinks.Clear();
        }

        foreach (var link in replicaLinks)
        {
            link.Restore();
        }

        foreach (var host in hosts)
        {
            await host.DisposeAsync();
        }

        foreach (var link in replicaLinks)
        {
            await link.DisposeAsync();
        }

        linkOfA?.Restore();
        redisLink?.Restore();
        await base.DisposeAsync();
        try
        {
            if (linkOfA is not null)
            {
                await linkOfA.DisposeAsync();
            }

            if (redisLink is not null)
            {
                await redisLink.DisposeAsync();
            }
        }
        finally
        {
            if (Directory.Exists(pluginRoots))
            {
                Directory.Delete(pluginRoots, recursive: true);
            }
        }
    }

    private string NewPluginDirectory(string name) =>
        Directory.CreateDirectory(Path.Combine(pluginRoots, $"{name}-{Guid.NewGuid():N}")).FullName;

    private static void RecordHelperEvaluations(IServiceCollection services) =>
        services.AddSingleton<IHelperEvaluationQueue>(new HelperReconcilerReplicaTests.RecordingHelperQueue());
}
