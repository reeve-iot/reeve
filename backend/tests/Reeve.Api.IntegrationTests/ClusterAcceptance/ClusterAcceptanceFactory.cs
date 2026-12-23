using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class ClusterAcceptanceFactory : ReeveApiFactory, IAsyncLifetime, IClusterTestServices
{
    internal const int ReplicaCount = 4;

    private static readonly TimeSpan FleetServing = TimeSpan.FromMinutes(3);

    private readonly SemaphoreSlim peersLock = new(1, 1);
    private readonly List<FencedReplica> live = [];
    private readonly Dictionary<FencedReplica, DatabaseLink> links = [];
    private readonly List<Func<Task>> restores = [];
    private (FencedReplica B, FencedReplica C)? peers;
    private DatabaseLink? linkOfA;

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
        linkOfA ??= new DatabaseLink(PostgresConnectionString);
        builder.UseSetting("ConnectionStrings:PrimaryDatabase", linkOfA.ConnectionString);
        builder.ConfigureServices(services =>
        {
            Mutexes.Install(services);
            FenceSteps.Install(services);
            services.AddSingleton(Journal);
            services.AddClusterUnit<AcceptanceProbeUnit>(UnitJournal.Kind, options =>
            {
                options.Policy = AdoptionPolicy.Placer;
                options.Convergent = false;
                options.StartTime = TimeSpan.Zero;
            });
        });
    }

    internal UnitJournal Journal { get; } = new();

    internal MutexJournal Mutexes { get; } = new();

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

    internal async Task<FencedReplica> StartReplicaAsync(
        string name, Action<IServiceCollection>? services = null, IReadOnlyDictionary<string, string>? settings = null,
        string? replicaId = null)
    {
        var link = new DatabaseLink(PostgresConnectionString);
        var merged = new Dictionary<string, string>
        {
            ["Cluster:RejoinBackoff"] = "00:00:30",
            ["ConnectionStrings:PrimaryDatabase"] = link.ConnectionString,
        };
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
            throw;
        }

        lock (live)
        {
            live.Add(replica);
            links[replica] = link;
        }

        return replica;
    }

    internal async Task StopReplicaAsync(FencedReplica replica)
    {
        DatabaseLink? link;
        lock (live)
        {
            live.Remove(replica);
            links.Remove(replica, out link);
        }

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

    internal static async Task FenceAsync(IServiceProvider host)
    {
        await FencedReplica.EndMembershipAsync(host);
        await ReplicaPhases.WaitUntilNotAsync(host, ReplicaPhase.Serving, FleetServing);
    }

    internal async Task<FencedReplica> StoppableHolderAsync(string kind)
    {
        var holder = await UnitKinds.WaitForHolderAsync(Hosts, kind);
        if (holder == Services)
        {
            await using (await RejoinBar.RaiseAsync(this, Services))
            {
                await FenceAsync(Services);
                holder = await UnitKinds.WaitForHolderAsync(Hosts.Where(host => host != Services).ToArray(), kind);
            }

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
            foreach (var undo in undos)
            {
                await undo();
            }

            await AssertAllServingAsync(FleetServing);
        }
        catch (Exception restoreFailure) when (historyFailure is not null)
        {
            throw new AggregateException("The fleet did not restore after the history failed.", historyFailure, restoreFailure);
        }
    }

    private void ReconnectAll()
    {
        linkOfA?.Restore();
        lock (live)
        {
            foreach (var link in links.Values)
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

        DatabaseLink[] replicaLinks;
        lock (live)
        {
            replicaLinks = [.. links.Values];
            links.Clear();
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
        await base.DisposeAsync();
        if (linkOfA is not null)
        {
            await linkOfA.DisposeAsync();
        }
    }

    private static void RecordHelperEvaluations(IServiceCollection services) =>
        services.AddSingleton<IHelperEvaluationQueue>(new HelpersAcrossReplicasTests.RecordingHelperQueue());
}
