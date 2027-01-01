using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class ClusterAcceptanceFactory : ReeveApiFactory, IAsyncLifetime, IClusterTestServices
{
    internal const int ReplicaCount = 4;

    private readonly SemaphoreSlim peersLock = new(1, 1);
    private readonly List<ReplicaHost> live = [];
    private readonly Dictionary<ReplicaHost, DatabaseLink> links = [];
    private readonly List<Func<Task>> restores = [];
    private (ReplicaHost B, ReplicaHost C)? peers;
    private DatabaseLink? linkOfA;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Workflow:Engine:ReplicaId", $"acc-a-{Guid.NewGuid():N}");
        linkOfA ??= new DatabaseLink(PostgresConnectionString);
        builder.UseSetting("ConnectionStrings:PrimaryDatabase", linkOfA.ConnectionString);
        builder.ConfigureServices(services =>
        {
            var membership = new SiloMembershipOfHost();
            services.AddSingleton(membership);
            services.AddSingleton(new BackendSiloExtension(
                silo => silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(membership.TakeFrom)));
        });
    }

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

    internal async Task<ReplicaHost> StartReplicaAsync(
        string name, Action<IServiceCollection>? services = null, IReadOnlyDictionary<string, string>? settings = null,
        string? replicaId = null)
    {
        var link = new DatabaseLink(PostgresConnectionString);
        var merged = new Dictionary<string, string>
        {
            ["ConnectionStrings:PrimaryDatabase"] = link.ConnectionString,
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            merged[key] = value;
        }

        ReplicaHost replica;
        try
        {
            replica = await ReplicaHost.StartServingAsync(this, services, merged, name, replicaId);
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

    internal async Task StopReplicaAsync(ReplicaHost replica)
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

            await DeclareDeadWhereStillMemberAsync(replica.ReplicaId);
        }
    }

    private async Task DeclareDeadWhereStillMemberAsync(string replicaId)
    {
        var replicas = Services.GetRequiredService<BackendReplicas>();
        if (replicas.AddressOf(replicaId) is not { } silo)
        {
            return;
        }

        await Services.GetRequiredService<SiloMembershipOfHost>().Membership.TryKill(silo);
        await Waits.UntilAsync(() => replicas.AddressOf(replicaId) is null, $"A sees the silo of {replicaId} declared dead");
    }

    internal ReplicaHost? ReplicaOf(IServiceProvider host)
    {
        lock (live)
        {
            return live.SingleOrDefault(replica => replica.Services == host);
        }
    }

    internal void Kill(IServiceProvider host) => LinkOf(host).Cut();

    internal void Reconnect(IServiceProvider host) => LinkOf(host).Restore();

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

    internal async Task<(ReplicaHost B, ReplicaHost C)> PeersAsync()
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

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        ReplicaHost[] hosts;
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

    private sealed class SiloMembershipOfHost : ILifecycleParticipant<ISiloLifecycle>
    {
        private IClusterMembershipService? membership;

        public IClusterMembershipService Membership =>
            membership ?? throw new InvalidOperationException("The silo of this host has not started.");

        public ILifecycleParticipant<ISiloLifecycle> TakeFrom(IServiceProvider silo)
        {
            membership = silo.GetRequiredService<IClusterMembershipService>();
            return this;
        }

        public void Participate(ISiloLifecycle lifecycle)
        {
        }
    }

    private static void RecordHelperEvaluations(IServiceCollection services) =>
        services.AddSingleton<IHelperEvaluationRequests>(new HelpersAcrossReplicasTests.RecordingHelperRequests());
}
