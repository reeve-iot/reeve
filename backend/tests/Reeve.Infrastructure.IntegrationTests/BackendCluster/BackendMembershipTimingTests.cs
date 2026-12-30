using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans.Configuration;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendMembershipTimingTests(ITestOutputHelper output)
{
    private static readonly TimeSpan RejoinLimit = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LongerThanAnEviction = (SiloHeartbeatWatch.SilentRounds + 1) * SiloHeartbeatWatch.Period + TimeSpan.FromSeconds(10);

    private static readonly SiloSetup Production = new() { GrainAssemblies = BackendSilo.GrainAssemblies, ProductionMembership = true };

    [Fact]
    public async Task A_replica_that_returns_at_a_new_address_after_a_crash_becomes_active_within_a_minute()
    {
        await using var cluster = await BackendTestCluster.StartAsync(0, Production);
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();
        await InsertCrashedSiloAsync(connection);

        var elapsed = Stopwatch.StartNew();
        var silo = await cluster.AddSiloAsync();
        elapsed.Stop();

        output.WriteLine($"Active after {elapsed.Elapsed.TotalSeconds:F1} s");
        (await cluster.ActiveSiloNamesAsync()).Should().Contain(silo.Name);
        elapsed.Elapsed.Should().BeLessThan(RejoinLimit);
    }

    [Fact]
    public async Task A_silo_votes_out_a_silent_peer_on_its_own_probes_alone()
    {
        await using var cluster = await BackendTestCluster.StartAsync(1, Production);

        var membership = cluster.Silos[0].Services.GetRequiredService<IOptions<ClusterMembershipOptions>>().Value;

        membership.EnableIndirectProbes.Should().BeFalse();
        membership.EnableConnectionLivenessCheck.Should().BeFalse();
    }

    [Fact]
    public async Task A_membership_table_that_can_be_read_but_not_written_for_a_while_costs_no_silo_its_membership()
    {
        await using var cluster = await BackendTestCluster.StartAsync(2, Production);
        var before = await ActiveRowsAsync(cluster);
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var hold = new NpgsqlCommand("LOCK TABLE orleansmembershiptable IN SHARE MODE", connection, transaction);
            await hold.ExecuteNonQueryAsync();
            await Spin.UntilAsync(
                async () => await NewestAliveAgeAsync(connection, transaction) > LongerThanAnEviction,
                2 * LongerThanAnEviction,
                "the alive times did not grow old behind the lock");
            await transaction.CommitAsync();
        }

        await Spin.UntilAsync(
            async () => await OldestAliveAgeAsync(connection) < TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(2),
            "the silos did not write their alive times again");

        (await ActiveRowsAsync(cluster)).Should().BeEquivalentTo(before).And.HaveCount(2);
        cluster.Silos.Should().OnlyContain(silo => silo.FatalError == null && silo.Replicas.Active.Count == 2);
    }

    private static async Task InsertCrashedSiloAsync(NpgsqlConnection connection)
    {
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO orleansmembershipversiontable (deploymentid) VALUES ('backend');
            INSERT INTO orleansmembershiptable
                (deploymentid, address, port, generation, siloname, hostname, status, proxyport, starttime, iamalivetime)
            VALUES
                ('backend', '127.0.0.2', 11111, 1, 'backend/1.0.0+test/replica-0', 'crashed', 3, 0,
                 clock_timestamp(), clock_timestamp())
            """,
            connection);
        await insert.ExecuteNonQueryAsync();
    }

    private static Task<TimeSpan> NewestAliveAgeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        AliveAgeAsync("max", connection, transaction);

    private static Task<TimeSpan> OldestAliveAgeAsync(NpgsqlConnection connection) => AliveAgeAsync("min", connection, null);

    private static async Task<TimeSpan> AliveAgeAsync(string pick, NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        await using var read = new NpgsqlCommand(
            $"SELECT clock_timestamp() - {pick}(iamalivetime) FROM orleansmembershiptable", connection, transaction);
        return (TimeSpan)(await read.ExecuteScalarAsync())!;
    }

    private static async Task<IReadOnlyList<string>> ActiveRowsAsync(BackendTestCluster cluster)
    {
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand(
            "SELECT address || ':' || port || '@' || generation FROM orleansmembershiptable WHERE status = 3", connection);
        var rows = new List<string>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
