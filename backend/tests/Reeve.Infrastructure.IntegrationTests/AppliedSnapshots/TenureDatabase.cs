using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

internal sealed class TenureDatabase
{
    private readonly string connectionString;

    private TenureDatabase(string connectionString, long timeline, string kind)
    {
        this.connectionString = connectionString;
        Timeline = timeline;
        KindOf = kind;
    }

    public string KindOf { get; }

    public long Timeline { get; }

    public static async Task<TenureDatabase> CreateAsync(string connectionString, string kind)
    {
        var services = new ServiceCollection();
        services.AddReeveClusterMigrations(options => options.ConnectionString = connectionString);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IClusterMigrationRunner>().MigrateAsync();

        await using var connection = await OpenAsync(connectionString);
        return new TenureDatabase(connectionString, await ScalarAsync<long>(connection, "SELECT reeve_cluster.server_timeline()"), kind);
    }

    public async Task<Tenure> TakeOverAsync(string replica)
    {
        await using var connection = await OpenAsync(connectionString);
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecAsync(
            connection,
            """
            INSERT INTO reeve_cluster.member (replica_id, epoch, state, lease_expires_at, version, protocol, process_id)
            VALUES (@replica, nextval('reeve_cluster.member_epoch'), 'active', clock_timestamp() + interval '1 minute', '0.3.1', 1, gen_random_uuid())
            """,
            ("replica", replica));
        var token = await ScalarOrNullAsync(
            connection,
            """
            UPDATE reeve_cluster.owned o
               SET owner_replica = m.replica_id, owner_epoch = m.epoch, token = reeve_cluster.draw_token()
              FROM reeve_cluster.member m
             WHERE o.kind = @kind AND o.key = @kind AND m.replica_id = @replica
            RETURNING o.token
            """,
            ("kind", KindOf),
            ("replica", replica))
            ?? await ScalarAsync<long>(
                connection,
                """
                INSERT INTO reeve_cluster.owned (kind, key, owner_replica, owner_epoch, token)
                SELECT @kind, @kind, replica_id, epoch, reeve_cluster.draw_token() FROM reeve_cluster.member WHERE replica_id = @replica
                RETURNING token
                """,
                ("kind", KindOf),
                ("replica", replica));
        await transaction.CommitAsync();
        return new Tenure(KindOf, token, Timeline);
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long?> ScalarOrNullAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync() as long?;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }
}

internal sealed class Tenure(string kind, long token, long timeline) : OwnedContext
{
    private volatile bool stopped;

    public long Timeline => timeline;

    public void Stop() => stopped = true;

    public override string Kind => kind;

    public override string Key => kind;

    public override long Token => token;

    public override IGeneration Configuration => throw new NotSupportedException();

    public override void EnsureOwner()
    {
        if (stopped)
        {
            throw new OwnershipLostException();
        }
    }

    public override Task EndAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
