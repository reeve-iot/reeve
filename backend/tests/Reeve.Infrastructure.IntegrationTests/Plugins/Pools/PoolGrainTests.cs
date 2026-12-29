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
public sealed class PoolGrainTests(PoolGrainCluster cluster) : IClassFixture<PoolGrainCluster>, IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(1);
    private const string Away = "Host=127.0.0.1;Port=1;Database=away;Username=none;Password=none;Timeout=2";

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
        first.Database = Away;

        var apply = () => first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        await apply.Should().ThrowAsync<Exception>();
        cluster.SentTo(pool).Should().BeEmpty();
        first.Sink.DidNotReceive().Apply(pool, Arg.Any<PoolObserved>());

        first.Database = cluster.Database;
        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task An_instance_another_pool_still_runs_is_held_back_until_that_pool_is_free_of_it_even_while_the_pool_is_marked_lost()
    {
        var instance = await ArrangeAsync(first);
        var left = await KnownAsync(connected: true);
        cluster.Answers[left] = () => Task.FromResult(Observed(instance, new InstanceState.Stopping()));

        var held = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        first.Lost[left] = true;
        var lost = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        first.Lost.Clear();
        cluster.Answers[left] = () => Task.FromResult(Observed(instance, new InstanceState.Stopped()));
        var free = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        held.Held.Should().Equal(instance);
        lost.Held.Should().Equal(instance);
        free.Held.Should().BeEmpty();
        cluster.SentTo(pool).Select(set => set.Desired.Instances.Count).Should().Equal(0, 0, 1);
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("running")]
    [InlineData("stopping")]
    public async Task An_instance_new_to_the_pool_is_held_back_while_the_pool_it_left_answers_that_it_may_still_run_there(string left)
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected: true);
        cluster.Answers[old] = () => Task.FromResult(Observed(instance, left switch
        {
            "starting" => new InstanceState.Starting(),
            "running" => new InstanceState.Running([], new InstanceBuild(type, "sha", "digest", 1), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1),
            _ => new InstanceState.Stopping(),
        }));

        var held = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        cluster.Answers[old] = () => Task.FromResult(Observed(instance, new InstanceState.Stopped()));
        var free = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        held.Held.Should().Equal(instance);
        held.Unready.Should().BeEmpty();
        free.Held.Should().BeEmpty();
        cluster.SentTo(pool).Select(set => set.Desired.Instances.Count).Should().Equal(0, 1);
    }

    [Fact]
    public async Task An_instance_last_seen_failed_in_the_pool_it_left_is_held_back_while_that_pool_answers_that_it_runs_again()
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected: true);
        Shows(old, instance, new InstanceState.Failed(new Fault("instance_start_failed", "It failed.", new Dictionary<string, string>())), 1);
        cluster.Answers[old] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));

        var applied = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        applied.Held.Should().Equal(instance);
        cluster.SentTo(pool).Should().ContainSingle().Which.Desired.Instances.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_instance_new_to_the_pool_is_left_as_it_is_while_another_pool_with_a_live_silo_does_not_answer(bool connected)
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected);
        cluster.Answers[old] = () => throw new TimeoutException("The pool does not answer.");
        first.Alive[old] = true;

        var silent = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        first.Alive.Clear();
        var gone = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        silent.Held.Should().BeEmpty();
        var unready = silent.Unready.Should().ContainSingle().Subject;
        unready.InstanceId.Should().Be(instance);
        unready.Reason.Should().Contain(old);
        gone.Unready.Should().BeEmpty();
        var sent = cluster.SentTo(pool);
        sent[0].Desired.Instances.Should().BeEmpty();
        sent[0].Desired.Unready.Should().Equal(instance);
        sent[1].Desired.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        sent[1].Desired.Unready.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_last_seen_stopping_in_the_pool_it_returns_to_is_held_back_while_the_pool_it_leaves_answers_that_it_starts()
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected: true);
        Shows(pool, instance, new InstanceState.Stopping(), 1);
        cluster.Answers[old] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));

        var applied = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        applied.Held.Should().Equal(instance);
        cluster.SentTo(pool).Should().ContainSingle().Which.Desired.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_left_the_pool_and_returns_is_held_back_while_the_pool_it_leaves_still_runs_it()
    {
        var instance = await ArrangeAsync(first);
        var other = await KnownAsync(connected: true);
        await ApplyAsync(first);
        await AssignAsync(other);
        (await ApplyAsync(first)).Instances.Should().BeEmpty();
        cluster.Answers[other] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));
        await AssignAsync(pool);

        var applied = (PoolApplied.Observed)await first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);

        applied.Held.Should().Equal(instance);
        cluster.SentTo(pool).Select(set => set.Desired.Instances.Count).Should().Equal(1, 0, 0);
    }

    [Fact]
    public async Task After_a_set_that_did_not_reach_the_pool_the_other_pools_are_asked_again()
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected: true);
        cluster.Unreachable[pool] = true;
        var apply = () => first.Applies.ApplyAsync(pool, CancellationToken.None).WaitAsync(Guard);
        await apply.Should().ThrowAsync<Exception>();
        cluster.Unreachable.Clear();
        cluster.Answers[old] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));

        var applied = (PoolApplied.Observed)await apply();

        applied.Held.Should().Equal(instance);
        cluster.SentTo(pool).Should().ContainSingle().Which.Desired.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_the_pool_already_runs_follows_the_set_of_a_new_grain_while_another_pool_does_not_answer()
    {
        var instance = await ArrangeAsync(first);
        var other = await KnownAsync(connected: false);
        first.Alive[other] = true;
        cluster.Answers[pool] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));

        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task An_instance_the_pool_runs_follows_the_set_again_once_its_type_is_loaded_while_another_pool_does_not_answer()
    {
        var instance = await ArrangeAsync(first);
        var other = await KnownAsync(connected: false);
        first.Alive[other] = true;
        cluster.Answers[pool] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));
        first.Loads[type] = new PooledTypeLoad.Behind();
        (await ApplyAsync(first)).Unready.Should().Equal(instance);
        first.Loads.Clear();

        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task A_pool_marked_lost_that_does_not_answer_holds_no_instance_back()
    {
        var instance = await ArrangeAsync(first);
        var old = await KnownAsync(connected: false);
        first.Alive[old] = true;
        first.Lost[old] = true;

        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task An_instance_the_pool_was_already_sent_follows_the_set_while_another_pool_does_not_answer()
    {
        var instance = await ArrangeAsync(first);
        await ApplyAsync(first);
        var other = await KnownAsync(connected: false);
        first.Alive[other] = true;

        (await ApplyAsync(first)).Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task A_tick_over_a_settled_pool_sweeps_the_supervisor_and_neither_reads_the_database_nor_sends_a_set()
    {
        var instance = await SettledAsync();
        await ChangeAsync(rows => rows.Where(row => row.Id == instance).ExecuteUpdateAsync(row => row.SetProperty(item => item.IsEnabled, false)));
        first.Database = Away;

        var kept = await KeepAsync(first);

        kept.Observation.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        kept.Held.Should().BeEmpty();
        kept.Unready.Should().BeEmpty();
        kept.Refused.Should().BeEmpty();
        cluster.Swept(pool).Should().Be(1);
        cluster.SentTo(pool).Should().ContainSingle();
    }

    [Fact]
    public async Task A_tick_after_the_configuration_of_the_replica_changed_applies_the_set()
    {
        var instance = await SettledAsync();
        await ChangeAsync(rows => rows.Where(row => row.Id == instance).ExecuteUpdateAsync(row => row.SetProperty(item => item.ConfigRevision, 7)));
        first.Config.Publish();

        await KeepAsync(first);
        await KeepAsync(first);

        cluster.SentTo(pool).Should().HaveCount(2);
        cluster.SentTo(pool)[^1].Desired.Instances.Should().ContainSingle().Which.Build.ConfigurationVersion.Should().Be(7);
        cluster.Swept(pool).Should().Be(1);
    }

    [Theory]
    [InlineData("held")]
    [InlineData("refused")]
    [InlineData("unready")]
    public async Task A_tick_after_an_apply_that_left_an_instance_out_applies_again(string left)
    {
        var instance = await ArrangeAsync(first);
        first.Config.Publish();
        switch (left)
        {
            case "held":
                var old = await KnownAsync(connected: true);
                cluster.Answers[old] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));
                break;
            case "refused":
                first.Loads[type] = new PooledTypeLoad.Refused("The manifest is missing.");
                break;
            default:
                first.Loads[type] = new PooledTypeLoad.Behind();
                break;
        }

        await ApplyAsync(first);
        await KeepAsync(first);

        cluster.SentTo(pool).Should().HaveCount(2);
        cluster.Swept(pool).Should().Be(0);
    }

    [Fact]
    public async Task A_tick_whose_sweep_shows_other_instances_than_were_sent_applies_the_set()
    {
        var instance = await SettledAsync();
        cluster.Answers[pool] = () => Task.FromResult(new PoolObserved("build", [], new ObservationStamp(Guid.Empty, 1, 2)));

        await KeepAsync(first);

        cluster.Swept(pool).Should().Be(1);
        cluster.SentTo(pool).Should().HaveCount(2);
        cluster.SentTo(pool)[^1].Desired.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
    }

    [Fact]
    public async Task A_tick_whose_sweep_fails_applies_the_set_at_once()
    {
        await SettledAsync();
        cluster.Unsweepable[pool] = true;

        await KeepAsync(first);

        cluster.SentTo(pool).Should().HaveCount(2);
    }

    [Fact]
    public async Task While_the_database_is_away_a_tick_that_has_to_apply_fails_and_sends_nothing()
    {
        await SettledAsync();
        first.Database = Away;
        cluster.Answers[pool] = () => Task.FromResult(new PoolObserved("build", [], new ObservationStamp(Guid.Empty, 1, 2)));

        var keep = () => first.Applies.KeepAsync(pool, CancellationToken.None).WaitAsync(Guard);

        await keep.Should().ThrowAsync<Exception>();
        await keep.Should().ThrowAsync<Exception>();
        cluster.SentTo(pool).Should().ContainSingle();
    }

    public void Dispose()
    {
        foreach (var replica in new[] { first, second })
        {
            replica.Connected.Clear();
            replica.Alive.Clear();
            replica.Lost.Clear();
            replica.Loads.Clear();
            replica.Database = cluster.Database;
        }
    }

    private async Task<Guid> SettledAsync()
    {
        var instance = await ArrangeAsync(first);
        first.Config.Publish();
        cluster.Answers[pool] = () => Task.FromResult(Observed(instance, new InstanceState.Starting()));
        await ApplyAsync(first);
        return instance;
    }

    private async Task<PoolApplied.Observed> KeepAsync(PoolReplica replica) =>
        (await replica.Applies.KeepAsync(pool, CancellationToken.None).WaitAsync(Guard)).Should().BeOfType<PoolApplied.Observed>().Subject;

    private async Task<string> KnownAsync(bool connected)
    {
        var poolId = $"{pool}-old";
        await using var db = cluster.Open();
        db.PluginPools.Add(new PluginPool(poolId, poolId, "hash", DateTimeOffset.UtcNow, requiredProcesses: 1));
        await db.SaveChangesAsync();
        if (connected)
        {
            first.Connected[poolId] = true;
        }

        return poolId;
    }

    private static PoolObserved Observed(Guid instance, InstanceState state) =>
        new("build", [new ObservedInstance(instance, 0, state)], new ObservationStamp(Guid.Empty, 1, 1));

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

    private async Task AssignAsync(string poolId)
    {
        await using var db = cluster.Open();
        await db.PluginPoolAssignments.Where(assignment => assignment.PluginTypeId == type).ExecuteDeleteAsync();
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(type, poolId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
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

    internal ConcurrentDictionary<string, Func<Task<PoolObserved>>> Answers { get; } = new();

    internal ConcurrentDictionary<string, bool> Unreachable { get; } = new();

    internal ConcurrentDictionary<string, bool> Unsweepable { get; } = new();

    private readonly ConcurrentDictionary<string, int> swept = new();

    internal int Swept(string poolId) => swept.GetValueOrDefault(poolId);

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
                var supervisors = new RecordingSupervisors(this, name);
                services.AddSingleton<IPoolSupervisors>(supervisors);
                services.AddSingleton(replica.Builds);
                services.AddSingleton<IConfigView<PluginConfig>>(replica.Config);
                services.AddBackendSiloService<IConfigView<PluginConfig>>();
                services.AddSingleton(new PoolCopySearch(replica.Roster, supervisors, replica.LossAlerts, replica.Liveness, TimeProvider.System));
                services.AddScoped(_ => Open(replica.Database));
                services.AddBackendSiloService<IPoolClientRoster>();
                services.AddBackendSiloService<IPoolSupervisors>();
                services.AddBackendSiloService<IPooledTypeBuilds>();
                services.AddBackendSiloService<PoolCopySearch>();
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
            if (cluster.Unreachable.ContainsKey(pool.PoolId))
            {
                cluster.running.AddOrUpdate(pool.PoolId, 0, (_, count) => count - 1);
                throw new TimeoutException("The set does not reach the pool.");
            }

            cluster.sent.Enqueue(new SentSet(replica, pool.PoolId, desired));
            cluster.running.AddOrUpdate(pool.PoolId, 0, (_, count) => count - 1);
            return await ObserveAsync(pool, cancellationToken);
        }

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> SweepAsync(ConnectedPool pool, CancellationToken cancellationToken)
        {
            cluster.swept.AddOrUpdate(pool.PoolId, 1, (_, count) => count + 1);
            return cluster.Unsweepable.ContainsKey(pool.PoolId)
                ? throw new NotSupportedException("The pool does not know the method.")
                : ObserveAsync(pool, cancellationToken);
        }

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
            cluster.Answers.TryGetValue(pool.PoolId, out var answer) ? answer() : Task.FromResult(new PoolObserved("build", [], new ObservationStamp(Guid.Empty, 1, 0)));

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
        Liveness.AnySiloAliveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => Alive.ContainsKey(call.ArgAt<string>(0)));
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

    public ConcurrentDictionary<string, bool> Alive { get; } = new();

    public ConcurrentDictionary<string, bool> Lost { get; } = new();

    public ConcurrentDictionary<string, PooledTypeLoad> Loads { get; } = new();

    public IPoolClientRoster Roster { get; } = Substitute.For<IPoolClientRoster>();

    public IPooledTypeBuilds Builds { get; } = Substitute.For<IPooledTypeBuilds>();

    public FakePluginConfigView Config { get; } = new();

    public IPoolLossAlerts LossAlerts { get; } = Substitute.For<IPoolLossAlerts>();

    public IPoolSiloLiveness Liveness { get; } = Substitute.For<IPoolSiloLiveness>();

    public PooledProxies Proxies { get; }

    public IPoolObservationSink Sink { get; } = Substitute.For<IPoolObservationSink>();

    public IPoolApplies Applies { get; set; } = null!;
}
