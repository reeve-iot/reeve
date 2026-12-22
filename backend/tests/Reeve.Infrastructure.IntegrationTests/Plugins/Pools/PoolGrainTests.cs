using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orleans;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PoolGrainTests(PoolGrainCluster cluster) : IClassFixture<PoolGrainCluster>
{
    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(1);

    private readonly string pool = $"pool-{Guid.NewGuid():N}"[..20];
    private readonly string type = $"fixture.{Guid.NewGuid():N}";
    private readonly PoolReplica first = cluster.First;
    private readonly PoolReplica second = cluster.Second;

    [Fact]
    public async Task The_set_follows_the_stored_rows_when_an_instance_is_enabled_configured_and_disabled()
    {
        var instance = await ArrangeAsync(first, second);

        var started = await ApplyAsync(first);
        await ChangeAsync(rows => rows.Where(row => row.Id == instance).ExecuteUpdateAsync(row => row.SetProperty(item => item.ConfigRevision, 7)));
        var configured = await ApplyAsync(first);
        await ChangeAsync(rows => rows.Where(row => row.Id == instance).ExecuteUpdateAsync(row => row.SetProperty(item => item.IsEnabled, false)));
        var disabled = await ApplyAsync(first);

        started.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        configured.Instances.Should().ContainSingle().Which.Build.ConfigurationVersion.Should().Be(7);
        disabled.Instances.Should().BeEmpty();
        disabled.Unready.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_replicas_that_apply_at_the_same_time_reach_one_grain_that_sends_the_same_set_one_after_the_other()
    {
        var instance = await ArrangeAsync(first, second);

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(index => (index % 2 == 0 ? first : second).Applies.ApplyAsync(pool, CancellationToken.None))).WaitAsync(Guard);

        var sent = cluster.SentTo(pool);
        answers.Should().AllBeOfType<PoolApplied.Observed>();
        sent.Should().HaveCount(10);
        sent.Select(set => set.Replica).Distinct().Should().ContainSingle();
        sent.Should().OnlyContain(set => set.Desired.Instances.Count == 1 && set.Desired.Instances[0] == sent[0].Desired.Instances[0] && set.Desired.Instances[0].InstanceId == instance);
        cluster.Overlapped(pool).Should().BeFalse();
    }

    [Fact]
    public async Task A_type_the_replica_of_the_grain_has_not_loaded_is_named_as_unready_and_a_refused_one_as_refused_to_the_replica_that_asked()
    {
        var instance = await ArrangeAsync(first);
        var refusedType = $"refused.{Guid.NewGuid():N}";
        var refused = await AddInstanceAsync(refusedType);
        first.Loads[type] = new PooledTypeLoad.Behind();
        first.Loads[refusedType] = new PooledTypeLoad.Refused("The manifest is missing.");

        var applied = await second.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        applied.Should().BeOfType<PoolApplied.NotConnected>("the replica that asked has no connection, and the grain runs beside it");
        applied = await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        var observed = applied.Should().BeOfType<PoolApplied.Observed>().Subject;
        observed.Unready.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        observed.Refused.Should().ContainSingle().Which.Should().Be(new RefusedInstance(refused, refusedType, "The manifest is missing."));
        cluster.SentTo(pool).Should().ContainSingle().Which.Desired.Unready.Should().Equal(instance);
        first.Sink.Received(1).Apply(pool, observed.Observation);
        first.Sink.Received(1).Refuse(pool, Arg.Is<IReadOnlyList<RefusedInstance>>(list => list.Count == 1));
    }

    [Fact]
    public async Task A_grain_on_a_replica_that_lost_its_connection_hands_over_to_the_connected_replica_that_asks_next()
    {
        await ArrangeAsync(first);
        await ApplyAsync(first);
        first.Connected.TryRemove(pool, out _);
        second.Connected[pool] = true;

        var applied = await second.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        applied.Should().BeOfType<PoolApplied.Observed>();
        cluster.SentTo(pool).Select(set => set.Replica).Should().Equal(first.Name, second.Name);
    }

    [Fact]
    public async Task A_replica_without_a_connection_that_asks_leaves_the_grain_with_the_connected_replica_that_holds_it()
    {
        await ArrangeAsync(first);
        await ApplyAsync(first);

        (await ApplyAsync(second)).Instances.Should().ContainSingle();

        cluster.SentTo(pool).Select(set => set.Replica).Should().Equal(first.Name, first.Name);
    }

    [Fact]
    public async Task While_the_database_is_away_the_apply_fails_and_nothing_is_sent_to_the_pool()
    {
        var instance = await ArrangeAsync(first);
        first.Database = "Host=127.0.0.1;Port=1;Database=away;Username=none;Password=none;Timeout=2";

        var apply = () => first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        await apply.Should().ThrowAsync<Exception>();
        cluster.SentTo(pool).Should().BeEmpty();
        first.Sink.DidNotReceive().Apply(pool, Arg.Any<PoolObserved>());

        first.Database = cluster.Database;
        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task An_instance_another_pool_still_runs_is_held_back_until_that_pool_is_free_of_it_or_lost_everywhere()
    {
        var instance = await ArrangeAsync(first);
        var left = $"{pool}-old";
        Shows(left, instance, new InstanceState.Stopping(), 1);

        var held = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        first.Lost[left] = true;
        var lost = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        first.Lost.Clear();
        Shows(left, instance, new InstanceState.Stopped(), 2);
        var free = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        held.Held.Should().Equal(instance);
        lost.Held.Should().BeEmpty();
        free.Held.Should().BeEmpty();
        cluster.SentTo(pool).Select(set => set.Desired.Instances.Count).Should().Equal(0, 1, 1);
    }

    private void Shows(string poolId, Guid instance, InstanceState state, long sequence) =>
        first.Proxies.Apply(poolId, new PoolObserved("build", [new ObservedInstance(instance, 0, state)], new ObservationStamp(Guid.Empty, 1, sequence)));

    private async Task<DesiredInstances> ApplyAsync(PoolReplica replica)
    {
        (await replica.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard)).Should().BeOfType<PoolApplied.Observed>();
        return cluster.SentTo(pool)[^1].Desired;
    }

    private async Task<Guid> ArrangeAsync(params PoolReplica[] connected)
    {
        foreach (var replica in connected)
        {
            replica.Connected[pool] = true;
        }

        await using var db = cluster.Open();
        db.PluginPools.Add(new PluginPool(pool, pool, "hash", DateTimeOffset.UtcNow, requiredProcesses: 1));
        await db.SaveChangesAsync();
        return await AddInstanceAsync(type);
    }

    private async Task<Guid> AddInstanceAsync(string typeId)
    {
        var instance = Guid.NewGuid();
        await using var db = cluster.Open();
        db.PluginInstances.Add(new PluginInstance(instance, typeId, "Fixture", true, DateTimeOffset.UtcNow));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, pool, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        return instance;
    }

    private async Task ChangeAsync(Func<IQueryable<PluginInstance>, Task<int>> change)
    {
        await using var db = cluster.Open();
        (await change(db.PluginInstances)).Should().Be(1);
    }
}

public sealed class PoolGrainCluster : IAsyncLifetime
{
    private readonly ConcurrentQueue<SentSet> sent = new();
    private readonly ConcurrentDictionary<string, int> running = new();
    private readonly ConcurrentDictionary<string, bool> overlapped = new();
    private readonly List<PoolReplica> replicas = [];
    private BackendTestCluster silos = null!;
    private ReeveDbContext database = null!;

    internal PoolReplica First => replicas[0];

    internal PoolReplica Second => replicas[1];

    internal string Database { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        Database = database.Database.GetConnectionString()!;
        silos = await BackendTestCluster.StartAsync(2, new SiloSetup
        {
            GrainAssemblies = BackendSilo.GrainAssemblies,
            Services = services =>
            {
                var name = $"silo-{replicas.Count}";
                var replica = new PoolReplica(name, Database);
                replicas.Add(replica);
                services.AddSingleton(replica.Roster);
                services.AddSingleton<IPoolSupervisors>(new RecordingSupervisors(this, name));
                services.AddSingleton(replica.Builds);
                services.AddSingleton(replica.LossAlerts);
                services.AddSingleton(replica.Proxies);
                services.AddScoped(_ => Open(replica.Database));
                services.AddBackendSiloService<IPoolClientRoster>();
                services.AddBackendSiloService<IPoolSupervisors>();
                services.AddBackendSiloService<IPooledTypeBuilds>();
                services.AddBackendSiloService<IPoolLossAlerts>();
                services.AddBackendSiloService<PooledProxies>();
            },
        });
        foreach (var (replica, silo) in replicas.Zip(silos.Silos))
        {
            replica.Applies = new PoolApplies(silo.Main.GetRequiredService<IBackendCluster>(), silo.Replicas, replica.Proxies, () => replica.Sink, TimeProvider.System);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await silos.DisposeAsync();
        await database.DisposeAsync();
    }

    internal ReeveDbContext Open() => Open(Database);

    internal IReadOnlyList<SentSet> SentTo(string poolId) => [.. sent.Where(set => set.PoolId == poolId)];

    internal bool Overlapped(string poolId) => overlapped.ContainsKey(poolId);

    private static ReeveDbContext Open(string connectionString) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);

    private sealed class RecordingSupervisors(PoolGrainCluster cluster, string replica) : IPoolSupervisors
    {
        public async Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken)
        {
            if (cluster.running.AddOrUpdate(pool.PoolId, 1, (_, count) => count + 1) > 1)
            {
                cluster.overlapped[pool.PoolId] = true;
            }

            await Task.Yield();
            cluster.sent.Enqueue(new SentSet(replica, pool.PoolId, desired));
            cluster.running.AddOrUpdate(pool.PoolId, 0, (_, count) => count - 1);
            return new PoolObserved("build", [], new ObservationStamp(Guid.Empty, 1, 0));
        }

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The grain of a pool only sends the set.");

        public Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The grain of a pool only sends the set.");
    }
}

internal sealed record SentSet(string Replica, string PoolId, DesiredInstances Desired);

internal sealed class PoolReplica
{
    public PoolReplica(string name, string database)
    {
        Name = name;
        Database = database;
        Roster.Connected().Returns(_ => [.. Connected.Keys.Select(poolId => new ConnectedPool(poolId, Substitute.For<IClusterClient>()))]);
        Builds.LoadOf(Arg.Any<string>(), Arg.Any<string?>()).Returns(call => Loads.GetValueOrDefault(call.ArgAt<string>(0)) ?? new PooledTypeLoad.Loaded("1.0.0"));
        Builds.BuildAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new PooledTypeBuild("sha", "digest", "Plugin.dll"));
        LossAlerts.OpenAsync(Arg.Any<CancellationToken>()).Returns(_ => Lost.Keys.ToHashSet());
        Proxies = new PooledProxies(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
            () => throw new InvalidOperationException(), Substitute.For<IConfigView<PluginConfig>>(), TimeProvider.System);
    }

    public string Name { get; }

    public string Database { get; set; }

    public ConcurrentDictionary<string, bool> Connected { get; } = new();

    public ConcurrentDictionary<string, bool> Lost { get; } = new();

    public ConcurrentDictionary<string, PooledTypeLoad> Loads { get; } = new();

    public IPoolClientRoster Roster { get; } = Substitute.For<IPoolClientRoster>();

    public IPooledTypeBuilds Builds { get; } = Substitute.For<IPooledTypeBuilds>();

    public IPoolLossAlerts LossAlerts { get; } = Substitute.For<IPoolLossAlerts>();

    public PooledProxies Proxies { get; }

    public IPoolObservationSink Sink { get; } = Substitute.For<IPoolObservationSink>();

    public IPoolApplies Applies { get; set; } = null!;
}
