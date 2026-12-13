using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolAlertFactsReaderTests : IDisposable
{
    private const string PooledTypeId = "acme-pooled";
    private const string NativeTypeId = "acme-native";
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly string databaseName = $"pool-facts-{Guid.NewGuid():N}";
    private readonly FakeTimeProvider time = new(Now);
    private readonly FixedPoolAssignments assignments = new();
    private readonly PoolReplicaDirectory directory;
    private readonly ServiceProvider services;
    private readonly List<IDisposable> publications = [];

    public PoolAlertFactsReaderTests()
    {
        directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, time);
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        foreach (var publication in publications)
        {
            publication.Dispose();
        }

        services.Dispose();
    }

    [Fact]
    public async Task The_pools_that_connect_are_the_rows_with_their_creation_and_required_count_and_a_row_named_default_only_when_it_connects()
    {
        await SeedAsync(
            new PluginPool("quiet", "Quiet", "hash", Now.AddDays(-1), requiredProcesses: 0),
            new PluginPool("edge", "Edge", "hash", Now.AddDays(-2)),
            new PluginPool(PoolIds.Default, "Default", "hash", Now.AddDays(-3), requiredProcesses: 0));

        var launched = await ReaderOf(DefaultPoolLaunch.Child).ReadAsync(CancellationToken.None);
        var connecting = await ReaderOf(DefaultPoolLaunch.None).ReadAsync(CancellationToken.None);

        launched.ConnectingPools.Select(pool => (pool.PoolId, pool.CreatedAtUtc, pool.RequiredProcesses))
            .Should().Equal(("edge", Now.AddDays(-2), 1), ("quiet", Now.AddDays(-1), 0));
        connecting.ConnectingPools.Select(pool => (pool.PoolId, pool.CreatedAtUtc, pool.RequiredProcesses))
            .Should().Equal((PoolIds.Default, Now.AddDays(-3), 0), ("edge", Now.AddDays(-2), 1), ("quiet", Now.AddDays(-1), 0));
    }

    [Fact]
    public async Task The_waiting_instances_of_a_pool_are_the_enabled_instances_of_the_pooled_types_assigned_to_it()
    {
        await SeedAsync(new PluginPool("edge", "Edge", "hash", Now));
        assignments.Assign(PooledTypeId, "edge");
        await SeedInstancesAsync(
            new PluginInstance(Guid.NewGuid(), PooledTypeId, "One", true, Now),
            new PluginInstance(Guid.NewGuid(), PooledTypeId, "Two", true, Now),
            new PluginInstance(Guid.NewGuid(), PooledTypeId, "Off", false, Now),
            new PluginInstance(Guid.NewGuid(), NativeTypeId, "Native", true, Now));

        var facts = await ReaderOf(DefaultPoolLaunch.None).ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Single(pool => pool.PoolId == "edge").WaitingInstances.Should().Be(2);
    }

    [Fact]
    public async Task The_instances_of_a_pooled_type_that_is_not_placed_wait_for_no_pool()
    {
        await SeedAsync(new PluginPool("edge", "Edge", "hash", Now));
        await SeedInstancesAsync(new PluginInstance(Guid.NewGuid(), PooledTypeId, "One", true, Now));

        var facts = await ReaderOf(DefaultPoolLaunch.None).ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Single().WaitingInstances.Should().Be(0);
    }

    [Fact]
    public async Task The_pools_this_replica_hosts_are_the_pools_that_connect_and_hold_a_session_here()
    {
        await SeedAsync(new PluginPool("edge", "Edge", "hash", Now));
        Publish("edge");
        Publish(PoolIds.Default);

        var launched = await ReaderOf(DefaultPoolLaunch.Child).ReadAsync(CancellationToken.None);
        var connecting = await ReaderOf(DefaultPoolLaunch.None).ReadAsync(CancellationToken.None);

        launched.HostedHere.Should().BeEquivalentTo("edge");
        connecting.HostedHere.Should().BeEquivalentTo("edge", PoolIds.Default);
    }

    [Fact]
    public async Task The_facts_carry_the_start_of_the_reading_process_and_the_first_dial_window()
    {
        var facts = await ReaderOf(DefaultPoolLaunch.Child).ReadAsync(CancellationToken.None);

        facts.ReaderStartedAtUtc.Should().Be(Now);
        facts.FirstDialWindow.Should().Be(PooledPlugin.FirstDialWindow);
    }

    [Fact]
    public async Task A_process_that_has_not_finished_starting_has_no_start_moment()
    {
        var facts = await ReaderOf(DefaultPoolLaunch.Child, startedHost: false).ReadAsync(CancellationToken.None);

        facts.ReaderStartedAtUtc.Should().BeNull();
    }

    private PoolAlertFactsReader ReaderOf(DefaultPoolLaunch launch, bool startedHost = true)
    {
        var launches = TestPoolLaunches.Of(launch);
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.Ordinal)
        {
            [PooledTypeId] = PooledType(),
            [NativeTypeId] = Substitute.For<IPluginFactory>(),
        };
        var registry = new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
        var local = new LocalHostedPools(directory, launches, Substitute.For<IPoolPlacements>(), Substitute.For<IPluginInstanceManager>(), Substitute.For<IPluginAssemblyChangeStore>());
        return new PoolAlertFactsReader(
            services.GetRequiredService<IServiceScopeFactory>(), () => registry, assignments, launches, () => local,
            startedHost ? StartedHosts.StartedNow(time) : StartedHosts.NotStarted(time));
    }

    private PooledPluginFactory PooledType()
    {
        var descriptor = new PluginTypeDescriptor(
            PooledTypeId,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false),
            new PluginPartsDescriptor([], [], []));
        return PooledFactories.Of(
            descriptor, PoolFixtureAssemblies.PathOf("PluginForPool"), directory, new PoolCalls(() => directory, TestPoolLaunches.Child()),
            new PooledBindings(), TimeProvider.System, PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3),
            PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance), 10_000, assignments: assignments);
    }

    private void Publish(string poolId) =>
        publications.Add(directory.Publish(
            new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None),
            _ => { }, CancellationToken.None));

    private async Task SeedAsync(params PluginPool[] pools)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.AddRange(pools);
        await db.SaveChangesAsync();
    }

    private async Task SeedInstancesAsync(params PluginInstance[] instances)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.AddRange(instances);
        await db.SaveChangesAsync();
    }
}
