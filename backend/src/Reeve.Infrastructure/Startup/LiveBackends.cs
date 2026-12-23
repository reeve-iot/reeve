using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.OrleansStore;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Startup;

public sealed record LiveBackend(string ReplicaId, string Build);

public sealed class LiveBackends(IOptions<OrleansDatabaseOptions> store, IConfiguration configuration)
{
    private static readonly TimeSpan StaleAfter = (3 * SiloMembershipTimings.TablePeriod) + TimeSpan.FromSeconds(15);

    private const string FreshSilos = $"""
        SELECT siloname
        FROM {OrleansDatabaseOptions.SchemaName}.orleansmembershiptable
        WHERE deploymentid = @cluster AND status <> @dead AND greatest(starttime, iamalivetime) > clock_timestamp() - @staleAfter
        """;

    private const string LeasedMembers = "SELECT replica_id, version FROM reeve_cluster.member WHERE lease_expires_at > clock_timestamp()";

    public async Task<IReadOnlyList<LiveBackend>> ReadOthersAsync(CancellationToken cancellationToken = default)
    {
        var own = ReplicaIdResolver.Require(configuration);
        var silos = await ReadAsync(
            store.Value.ConnectionString,
            new NpgsqlCommand(FreshSilos)
            {
                Parameters =
                {
                    new("cluster", BackendClusterIds.ClusterId),
                    new("dead", (int)SiloStatus.Dead),
                    new("staleAfter", StaleAfter),
                },
            },
            row => BackendSiloName.Parse(row.GetString(0)) is { } name ? new LiveBackend(name.ReplicaId, name.Build) : null,
            cancellationToken).ConfigureAwait(false);
        var members = await ReadAsync(
            configuration.GetConnectionString(OrleansDatabaseOptions.PrimaryConnectionStringName),
            new NpgsqlCommand(LeasedMembers),
            row => new LiveBackend(row.GetString(0), row.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return
        [
            .. silos.Concat(members)
                .Where(backend => backend.ReplicaId != own)
                .DistinctBy(backend => backend.ReplicaId)
                .OrderBy(backend => backend.ReplicaId, StringComparer.Ordinal),
        ];
    }

    private static async Task<IReadOnlyList<LiveBackend>> ReadAsync(
        string? connectionString, NpgsqlCommand query, Func<NpgsqlDataReader, LiveBackend?> read, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await using var command = query;
        command.Connection = connection;
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var found = new List<LiveBackend>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (read(reader) is { } backend)
                {
                    found.Add(backend);
                }
            }

            return found;
        }
        catch (PostgresException missing) when (missing.SqlState is PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }
}
