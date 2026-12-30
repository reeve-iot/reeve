using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class CutOffSiloTests
{
    private const int Grains = 40;

    private const int PoolSize = 10;

    private const int ProductionCommandSeconds = 30;

    private static readonly TimeSpan EvictionPatience = (SiloHeartbeatWatch.SilentRounds + 2) * SiloHeartbeatWatch.Period;

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private static readonly SiloSetup Production = new() { ProductionMembership = true };

    [Fact]
    public async Task A_silo_that_loses_the_database_but_answers_its_peers_leaves_the_cluster_and_ends_once_it_reads_the_table_again()
    {
        await using var cluster = await BackendTestCluster.StartAsync(1, Production);
        var healthy = cluster.Silos[0];
        await using var link = new DatabaseLink(cluster.StoreConnectionString);
        var victim = await cluster.AddSiloAsync(Production with { StoreConnectionString = link.ConnectionString });
        cluster.Leave(victim);
        try
        {
            link.Cut();

            await Spin.UntilAsync(
                () => StatusOf(victim, healthy) == SiloStatus.Dead, EvictionPatience, "the silo without a database stayed in the cluster");
            victim.FatalError.Should().BeNull("a silo that cannot read the table does not know that it was declared dead");

            await cluster.AddSiloAsync();
            for (var index = 0; index < Grains; index++)
            {
                await healthy.Grains.GetGrain<ILocalProbeGrain>($"after-{index}").WhereAsync();
            }

            link.Restore();

            await Spin.UntilAsync(() => victim.FatalError is not null, Patience, "the silo declared dead went on");
            healthy.FatalError.Should().BeNull();
        }
        finally
        {
            link.Restore();
            await victim.KillAsync();
        }
    }

    [Fact]
    public async Task A_silo_whose_open_connections_all_go_silent_reaches_the_database_over_new_ones_and_stays()
    {
        await using var cluster = await BackendTestCluster.StartAsync(1, Production);
        var healthy = cluster.Silos[0];
        await using var link = new DatabaseLink(cluster.StoreConnectionString);
        var store = new NpgsqlConnectionStringBuilder(link.ConnectionString) { MaxPoolSize = PoolSize, CommandTimeout = ProductionCommandSeconds }.ConnectionString;
        var silo = await cluster.AddSiloAsync(Production with { StoreConnectionString = store });
        cluster.Leave(silo);
        try
        {
            await FillPoolAsync(store);
            link.SilenceOpenConnections();
            var silentSince = await NowAsync(cluster);

            await Spin.UntilAsync(
                async () => StatusOf(silo, healthy) == SiloStatus.Dead || await AliveTimeAsync(cluster, silo) > silentSince,
                Patience,
                "the silo neither wrote its alive time again nor left the cluster");

            StatusOf(silo, healthy).Should().Be(SiloStatus.Active);
        }
        finally
        {
            link.Cut();
            link.Restore();
            await silo.KillAsync();
        }
    }

    private static async Task FillPoolAsync(string store)
    {
        var connections = Enumerable.Range(0, PoolSize - 2).Select(_ => new NpgsqlConnection(store)).ToList();
        await Task.WhenAll(connections.Select(connection => connection.OpenAsync()));
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    private static Task<DateTime> NowAsync(BackendTestCluster cluster) =>
        ReadAsync(cluster, new NpgsqlCommand("SELECT clock_timestamp() AT TIME ZONE 'UTC'"));

    private static Task<DateTime> AliveTimeAsync(BackendTestCluster cluster, ClusterSilo silo) =>
        ReadAsync(cluster, new NpgsqlCommand("SELECT iamalivetime AT TIME ZONE 'UTC' FROM orleansmembershiptable WHERE siloname = @name")
        {
            Parameters = { new("name", silo.Name) },
        });

    private static async Task<DateTime> ReadAsync(BackendTestCluster cluster, NpgsqlCommand query)
    {
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();
        await using var command = query;
        command.Connection = connection;
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    private static SiloStatus StatusOf(ClusterSilo silo, ClusterSilo observer) =>
        observer.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.GetSiloStatus(silo.Address);
}
