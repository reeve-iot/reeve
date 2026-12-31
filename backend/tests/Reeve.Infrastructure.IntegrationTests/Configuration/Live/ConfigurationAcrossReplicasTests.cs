using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed class ConfigurationAcrossReplicasTests : IAsyncLifetime
{
    private const int MostTicks = 120;

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TimeToLoad = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentBag<string> alerts = [];
    private readonly Messages messages = new();
    private BackendTestCluster cluster = null!;
    private ClusterSilo first = null!;
    private ClusterSilo second = null!;

    public async ValueTask InitializeAsync()
    {
        messages.AreLost = true;
        cluster = await BackendTestCluster.StartAsync(0);
        var setup = new SiloSetup { Clock = clock, Services = Configure };
        first = await cluster.AddSiloAsync(setup);
        second = await cluster.AddSiloAsync(setup);
        await SecondHasReconciledAsync(1, "it did not reload when it subscribed");
        messages.AreLost = false;
        await SecondHasReconciledAsync(2, "it did not reload when the first replica met it");
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_save_is_seen_on_its_replica_when_it_returns_and_on_the_other_one_after_the_message()
    {
        await RenameHomeAsync("Harbour House");

        Home(first).Current.Name.Should().Be("Harbour House");
        await Spin.UntilAsync(() => Home(second).Current.Name == "Harbour House", Generous);
    }

    [Fact]
    public async Task A_zone_that_is_drawn_moved_or_removed_is_the_same_on_every_replica()
    {
        await using var scope = first.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var owner = Guid.NewGuid();
        db.SeedUser(owner);
        await db.SaveChangesAsync();
        var zones = new GeofenceService(db);

        var school = await zones.CreateGeofenceAsync(owner, new CreateGeofenceRequest("School", 52, 21, 100));
        await SeenEverywhereAsync(areas => areas is [{ Latitude: 52 }]);

        await zones.UpdateGeofenceAsync(school.Id, new UpdateGeofenceRequest("School", 53, 21, 100));
        await SeenEverywhereAsync(areas => areas is [{ Latitude: 53 }]);

        await zones.DeleteGeofenceAsync(school.Id);
        await SeenEverywhereAsync(areas => areas.Count == 0);

        async Task SeenEverywhereAsync(Func<IReadOnlyList<GeofenceArea>, bool> seen)
        {
            seen(Zones(first)).Should().BeTrue();
            await Spin.UntilAsync(() => seen(Zones(second)), Generous);
        }

        static IReadOnlyList<GeofenceArea> Zones(ClusterSilo silo) =>
            silo.Main.GetRequiredService<IConfigView<GeofenceState>>().Current.Areas;
    }

    [Fact]
    public async Task A_replica_that_missed_the_message_reads_the_change_once_it_can_be_reached()
    {
        messages.AreLost = true;

        await RenameHomeAsync("Hill House");

        await Spin.UntilAsync(() => messages.LostChanges > 0, Generous);
        Home(second).Current.Name.Should().NotBe("Hill House");
        messages.AreLost = false;
        await Spin.UntilAsync(() => Home(second).Current.Name == "Hill House", Generous);
    }

    [Fact]
    public async Task A_group_that_does_not_load_raises_its_alert_and_leaves_the_others_working()
    {
        await ExecuteAsync("ALTER TABLE integration.egress_allowlist_entry RENAME TO egress_allowlist_entry_away");
        await AnnounceAsync(ConfigGroup.Egress);

        await TickUntilAsync(() => alerts.Contains("Egress"));
        await RenameHomeAsync("Mill House");

        Home(first).Current.Name.Should().Be("Mill House");
        await Spin.UntilAsync(() => Home(second).Current.Name == "Mill House", Generous);
        alerts.Should().NotContain("Home");
        Snapshots(first).Single(snapshot => snapshot.Group == ConfigGroup.Egress).Status.IsLoaded.Should().BeTrue();
    }

    [Fact]
    public async Task While_the_database_is_away_every_replica_serves_its_last_state_and_reads_again_afterwards()
    {
        await RenameHomeAsync("Lake House");
        await Spin.UntilAsync(() => Home(second).Current.Name == "Lake House", Generous);

        await SetReachableAsync(false);
        foreach (var snapshot in Snapshots(first))
        {
            await AnnounceAsync(snapshot.Group);
        }

        await TickUntilAsync(() => cluster.Silos.All(silo => Snapshots(silo).All(snapshot => snapshot.Status.FailedLoads > 0)));
        cluster.Silos.Should().OnlyContain(silo => Home(silo).Current.Name == "Lake House");

        await SetReachableAsync(true);
        await TickUntilAsync(() => cluster.Silos.All(silo => Snapshots(silo).All(snapshot => snapshot.Status.FailedLoads == 0)));
        cluster.Silos.Should().OnlyContain(silo => Home(silo).Current.Name == "Lake House");
    }

    private static IConfigView<HomeConfig> Home(ClusterSilo silo) => silo.Main.GetRequiredService<IConfigView<HomeConfig>>();

    private static IEnumerable<IConfigSnapshot> Snapshots(ClusterSilo silo) => silo.Main.GetServices<IConfigSnapshot>();

    private async Task TickUntilAsync(Func<bool> condition)
    {
        for (var tick = 1; ; tick++)
        {
            clock.Advance(Tick);
            try
            {
                await Spin.UntilAsync(condition, TimeToLoad);
                return;
            }
            catch (TimeoutException) when (tick < MostTicks)
            {
            }
        }
    }

    private Task SecondHasReconciledAsync(int times, string because) =>
        Spin.UntilAsync(() => second.Main.GetRequiredService<ObservedBus>().Reconciled == times, Generous, because);

    private Task AnnounceAsync(ConfigGroup group) =>
        first.Main.GetRequiredService<IConfigChanges>().PublishAsync(group, CancellationToken.None);

    private async Task RenameHomeAsync(string name)
    {
        await using var scope = first.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Homes.SingleAsync(home => home.Id == SeedIds.HomeId)).Rename(name);
        await db.SaveChangesAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Database());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SetReachableAsync(bool reachable)
    {
        var name = new NpgsqlConnectionStringBuilder(Database()).Database;
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Database()) { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
             ALTER DATABASE "{name}" ALLOW_CONNECTIONS {reachable};
             SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name}' AND NOT {reachable};
             """, admin);
        await command.ExecuteNonQueryAsync();
    }

    private string Database() =>
        new NpgsqlConnectionStringBuilder(cluster.StoreConnectionString) { SearchPath = null, Pooling = false }.ConnectionString;

    private void Configure(IServiceCollection services)
    {
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = Database() })
            .Build());
        services.AddDbContext<ReeveDbContext>(
            (provider, options) => options.UseNpgsql(Database()).UseTimescaleDb().AddInterceptors(provider.GetServices<IInterceptor>()),
            optionsLifetime: ServiceLifetime.Singleton);
        services.AddClusterBus();
        services.AddSingleton(provider =>
        {
            provider.GetRequiredService<ReplicaLink>().Received += (channel, _) => messages.Take(channel);
            return new ObservedBus(provider.GetRequiredService<ClusterBus>());
        });
        services.AddSingleton<IClusterBus>(provider => provider.GetRequiredService<ObservedBus>());
        services.AddSingleton(Registry());
        services.AddSingleton<IReplicaIdentity>(new ReplicaIdentity("replica"));
        services.AddConfigurationCore().AddConfigurationWatch().AddHomeConfigGroup().AddEgressConfigGroup().AddGeofencesConfigGroup();
    }

    private IAlertRegistry Registry()
    {
        var registry = Substitute.For<IAlertRegistry>();
        registry.RaiseAsync(
                Arg.Do<AlertRaiseRequest>(raised => alerts.Add(raised.Fingerprint.Parameters["group"])), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return registry;
    }

    private sealed class Messages
    {
        public volatile bool AreLost;
        public volatile int LostChanges;

        public void Take(string channel)
        {
            if (!AreLost)
            {
                return;
            }

            if (channel == ClusterChannels.ConfigurationChanged)
            {
                Interlocked.Increment(ref LostChanges);
            }

            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class ObservedBus(IClusterBus bus) : IClusterBus
    {
        private int reconciled;

        public int Reconciled => Volatile.Read(ref reconciled);

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            bus.PublishAsync(channel, payload, cancellationToken);

        public Task PublishToAsync<T>(
            IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default) =>
            bus.PublishToAsync(replicaIds, channel, payload, cancellationToken);

        public IDisposable Subscribe<T>(
            string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) =>
            bus.Subscribe(channel, handler, onReconcile is null ? null : async ct =>
            {
                await onReconcile(ct);
                Interlocked.Increment(ref reconciled);
            });
    }
}
