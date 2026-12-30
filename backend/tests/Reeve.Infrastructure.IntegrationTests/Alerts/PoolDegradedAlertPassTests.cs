using Reeve.Workloads.Testing;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Workloads.Deployments;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Application.Workloads;
using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class PoolDegradedAlertPassTests
{
    private const string Pool = "garage";
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider time = new(T0);
    private readonly FakeConfigView<OpenAlertState> openAlerts = new();
    private readonly FakeConfigView<DeploymentState> deployments = new();
    private readonly IPoolMembership membership = Substitute.For<IPoolMembership>();
    private readonly PooledProxies proxies = new(
        new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
        () => throw new InvalidOperationException(), Substitute.For<IConfigView<PluginConfig>>(), TimeProvider.System);

    [Fact]
    public async Task A_pool_short_of_a_replica_for_two_minutes_raises_the_alert_once_and_clears_when_the_replica_returns()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pool = new PluginPool(Pool, "Garage", "hash", T0.AddDays(-1), requiredProcesses: 1);
        pool.SetReplicas(3);
        db.PluginPools.Add(pool);
        await db.SaveChangesAsync();
        var reconciler = Reconciler(db);

        Membership(active: 3);
        await ReconcileAsync(db, reconciler);
        Membership(active: 2);
        await Pass(db, reconciler, TimeSpan.FromSeconds(30));
        await Pass(db, reconciler, TimeSpan.FromMinutes(2));
        (await OpenAsync(db)).Should().BeEmpty();

        await Pass(db, reconciler, TimeSpan.FromSeconds(30));
        var raised = (await OpenAsync(db)).Should().ContainSingle().Subject;
        raised.Parameters["poolId"].Should().Be(Pool);
        (await Row(db)).Message.Should().Be("Pool 'garage' runs 2 of 3 replicas.");

        var raisedAt = time.GetUtcNow();
        await Pass(db, reconciler, TimeSpan.FromMinutes(5));
        var row = await Row(db);
        (row.Occurrence, row.OccurrenceCount, row.LastSeenAtUtc).Should().Be((1, 1, raisedAt));

        Membership(active: 3);
        await Pass(db, reconciler, TimeSpan.FromSeconds(30));
        (await OpenAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_alert_names_the_instances_the_pool_was_last_seen_starting()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginPools.Add(new PluginPool(Pool, "Garage", "hash", T0.AddDays(-1), requiredProcesses: 1));
        var starting = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(starting, "fixture.plugin", "Garage door", true, T0));
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "fixture.plugin", "Kitchen light", true, T0));
        await db.SaveChangesAsync();
        proxies.Apply(Pool, new PoolObserved("build", [new ObservedInstance(starting, 0, new InstanceState.Starting())], new ObservationStamp(Guid.Empty, 1, 0)));
        var reconciler = Reconciler(db);

        Membership(active: 0);
        await ReconcileAsync(db, reconciler);
        await Pass(db, reconciler, TimeSpan.FromMinutes(3));

        (await Row(db)).Message.Should().Be("Pool 'garage' runs 0 of 1 replicas. Last seen starting there: Garage door.");
    }

    private async Task Pass(ReeveDbContext db, ReplicaStatusAlertReconciler reconciler, TimeSpan advance)
    {
        time.Advance(advance);
        await ReconcileAsync(db, reconciler);
    }

    private async Task ReconcileAsync(ReeveDbContext db, ReplicaStatusAlertReconciler reconciler)
    {
        var workloads = WorkloadsTestContext.For(db);
        openAlerts.Publish(AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(db, CancellationToken.None)));
        var stored = await DeploymentsConfigGroup.LoadAsync(db, workloads, CancellationToken.None);
        deployments.Publish(new DeploymentState(stored.Applications, stored.Workloads, stored.Groups, stored.RetainedVolumes, stored.Pools));
        await reconciler.ReconcileAsync(CancellationToken.None);
    }

    private void Membership(int active) =>
        membership.ReadAllAsync(Pool, Arg.Any<CancellationToken>()).Returns(_ => new MembershipTableData(
            [.. Enumerable.Range(0, active).Select(index => Tuple.Create(Silo(index), "etag"))], new TableVersion(1, "v")));

    private MembershipEntry Silo(int index) => new()
    {
        SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111 + index), 1),
        Status = SiloStatus.Active,
        StartTime = time.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1),
        IAmAliveTime = time.GetUtcNow().UtcDateTime,
    };

    private ReplicaStatusAlertReconciler Reconciler(ReeveDbContext db)
    {
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var store = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        return new ReplicaStatusAlertReconciler(new FixedFleetReports(), Substitute.For<IPluginInstanceNames>(), store, openAlerts,
            new PoolAlertFactsReader(scopes, deployments, membership, proxies, time), clock, NullLogger<ReplicaStatusAlertReconciler>.Instance);
    }

    private static Task<IReadOnlyList<OpenAlertRef>> OpenAsync(ReeveDbContext db)
    {
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new EfOpenAlertReader(scopes).ListOpenAsync(["plugin.pool_degraded"]);
    }

    private static Task<AlertRow> Row(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().SingleAsync(row => row.Kind == "plugin.pool_degraded");
}
