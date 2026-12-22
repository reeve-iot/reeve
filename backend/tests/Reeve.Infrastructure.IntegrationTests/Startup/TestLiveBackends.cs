using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Startup;

namespace Reeve.Infrastructure.IntegrationTests.Startup;

internal static class TestLiveBackends
{
    public const string OwnReplicaId = "replica-own";

    public static LiveBackends Over(string connectionString, string? storeConnectionString = null) => new(
        Options.Create(new OrleansDatabaseOptions
        {
            ConnectionString = storeConnectionString ?? OrleansDatabaseOptions.InSchema(connectionString),
        }),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = OwnReplicaId,
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
        }).Build());

    public static async Task InsertSiloAsync(
        string connectionString, string siloName, int secondsSinceHeartbeat = 0, int status = 3, string cluster = "backend")
    {
        await ExecuteAsync(connectionString, string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO cluster.orleansmembershipversiontable (deploymentid) VALUES ('{cluster}') ON CONFLICT DO NOTHING;
            INSERT INTO cluster.orleansmembershiptable
                (deploymentid, address, port, generation, siloname, hostname, status, proxyport, starttime, iamalivetime)
            SELECT '{cluster}', '10.0.0.1', 11111, count(*), '{siloName}', 'host', {status}, 0,
                clock_timestamp() - interval '1 day', clock_timestamp() - interval '{secondsSinceHeartbeat} seconds'
            FROM cluster.orleansmembershiptable
            """));
    }

    public static Task MakeSilosStaleAsync(string connectionString) =>
        ExecuteAsync(connectionString, "UPDATE cluster.orleansmembershiptable SET iamalivetime = clock_timestamp() - interval '5 minutes'");

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
