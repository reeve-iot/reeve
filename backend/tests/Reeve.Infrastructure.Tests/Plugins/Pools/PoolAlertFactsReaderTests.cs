using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Workloads;
using Reeve.Tests.Shared;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolAlertFactsReaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly string databaseName = $"pool-facts-{Guid.NewGuid():N}";
    private readonly ServiceProvider services;
    private readonly FakeTimeProvider clock = new(Now);
    private readonly IPoolMembership membership = Substitute.For<IPoolMembership>();
    private readonly PooledProxies proxies = new(
        new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
        () => throw new InvalidOperationException(), new FixedPluginConfig(), TimeProvider.System);

    public PoolAlertFactsReaderTests()
    {
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options))
            .BuildServiceProvider();
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task The_pools_are_the_rows_with_their_required_count_in_the_order_of_their_ids()
    {
        await SeedAsync(
            new PluginPool("quiet", "Quiet", "hash", Now.AddDays(-1), requiredProcesses: 0),
            new PluginPool("busy", "Busy", "hash", Now.AddDays(-2), requiredProcesses: 1));

        var facts = await Reader().ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Select(pool => (pool.PoolId, pool.RequiredProcesses)).Should().Equal(("busy", 1), ("quiet", 0));
    }

    [Fact]
    public async Task Without_rows_there_are_no_pools()
    {
        var facts = await Reader().ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_needs_a_process_counts_its_alive_silos_against_its_replicas()
    {
        await SeedAsync(PoolWithReplicas("garage", replicas: 3));
        Table("garage", Silo(SiloStatus.Active, TimeSpan.FromSeconds(10)), Silo(SiloStatus.Dead, TimeSpan.FromSeconds(10)),
            Silo(SiloStatus.Active, PoolSiloLiveness.FreshnessBound + TimeSpan.FromSeconds(1)));

        var facts = await Reader().ReadAsync(CancellationToken.None);

        var pool = facts.ConnectingPools.Should().ContainSingle().Subject;
        (pool.Replicas, pool.Silos).Should().Be((3, new PoolSilos.Counted(1)));
    }

    [Fact]
    public async Task A_membership_that_cannot_be_read_is_unreadable_and_does_not_fail_the_read()
    {
        await SeedAsync(PoolWithReplicas("garage", replicas: 2));
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns<Task<MembershipTableData>>(_ => throw new InvalidOperationException("store down"));

        var facts = await Reader().ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Should().ContainSingle().Which.Silos.Should().BeOfType<PoolSilos.Unreadable>();
    }

    [Fact]
    public async Task A_pool_that_needs_no_process_has_its_membership_left_unread()
    {
        await SeedAsync(new PluginPool("quiet", "Quiet", "hash", Now.AddDays(-1), requiredProcesses: 0));

        var facts = await Reader().ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Should().ContainSingle().Which.Silos.Should().BeNull();
        await membership.DidNotReceiveWithAnyArgs().ReadAllAsync(default!, default);
    }

    [Fact]
    public async Task A_pool_whose_application_is_switched_off_reads_as_stopped_and_has_its_membership_left_unread()
    {
        await SeedAsync(Deployed("running", enabled: true), Deployed("stopped", enabled: false));
        Table("running", Silo(SiloStatus.Active, TimeSpan.FromSeconds(10)));

        var facts = await Reader().ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Select(pool => (pool.PoolId, pool.Stopped, pool.Silos)).Should().Equal(
            ("running", false, new PoolSilos.Counted(1)), ("stopped", true, null));
        await membership.DidNotReceive().ReadAllAsync("stopped", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task While_no_instance_is_starting_the_database_is_not_asked()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var reader = new PoolAlertFactsReader(
            scopes, new FakeConfigView<DeploymentState>(DeploymentStates.Of(pools: [new DeployedPool("quiet", null, 0, 1)])),
            membership, proxies, clock);

        var facts = await reader.ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Should().ContainSingle();
        scopes.ReceivedCalls().Should().BeEmpty();
    }

    private PluginPool Deployed(string id, bool enabled)
    {
        var application = new WorkloadApplication(Guid.NewGuid(), "plugin-pool", id,
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)), null, Now);
        application.SetEnabled(enabled, Now);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkloadApplications.Add(application);
        db.SaveChanges();
        return PluginPool.ForApplication(id, id, "hash", "protected", application.Id, Now);
    }

    private PoolAlertFactsReader Reader() => new(
        services.GetRequiredService<IServiceScopeFactory>(), new ComputedConfigView<DeploymentState>(Deployments), membership, proxies, clock);

    private DeploymentState Deployments()
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return DeploymentStates.Of(
            applications: [.. db.WorkloadApplications.AsEnumerable()
                .Select(row => new DeployedApplication(row.Id, row.TypeId, row.IsEnabled, row.CreatedAtUtc))],
            pools: [.. db.PluginPools.AsEnumerable()
                .Select(row => new DeployedPool(row.Id, row.ApplicationId, row.RequiredProcesses, row.Replicas))]);
    }

    private static PluginPool PoolWithReplicas(string id, int replicas)
    {
        var pool = new PluginPool(id, id, "hash", Now.AddDays(-1), requiredProcesses: 1);
        pool.SetReplicas(replicas);
        return pool;
    }

    private void Table(string poolId, params MembershipEntry[] entries) =>
        membership.ReadAllAsync(poolId, Arg.Any<CancellationToken>()).Returns(_ => new MembershipTableData(
            [.. entries.Select(entry => Tuple.Create(entry, "etag"))], new TableVersion(1, "v")));

    private MembershipEntry Silo(SiloStatus status, TimeSpan sinceIAmAlive) => new()
    {
        SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111), 1),
        Status = status,
        StartTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1),
        IAmAliveTime = clock.GetUtcNow().UtcDateTime - sinceIAmAlive,
    };

    private async Task SeedAsync(params PluginPool[] pools)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.AddRange(pools);
        await db.SaveChangesAsync();
    }
}
