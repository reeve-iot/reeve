using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal sealed class PlainMigrationFence : IMigrationFence
{
    public async Task<IMigrationTransaction> BeginAsync(OwnedContext owner, DbContext db, CancellationToken ct)
    {
        owner.EnsureOwner();
        return new Plain(await db.Database.BeginTransactionAsync(ct));
    }

    private sealed class Plain(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction inner) : IMigrationTransaction
    {
        public Task CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

internal sealed class TenureDatabase
{
    public const string Kind = ObjectStorageMigrationJob.Key;

    private readonly string connectionString;

    private TenureDatabase(string connectionString, long timeline, string kind)
    {
        this.connectionString = connectionString;
        Timeline = timeline;
        KindOf = kind;
    }

    public string KindOf { get; }

    public long Timeline { get; }

    public static async Task<TenureDatabase> CreateAsync(string connectionString, string kind = Kind)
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

internal sealed class DatabaseMigrationFence : IMigrationFence
{
    private readonly List<TimeSpan> durations = [];
    private int begins;
    private int hookDepth;

    public Func<int, Task>? BeforeBegin { get; set; }

    public Func<int, Task>? AfterCommit { get; set; }

    public IReadOnlyList<TimeSpan> Durations
    {
        get
        {
            lock (durations)
            {
                return [.. durations];
            }
        }
    }

    public async Task<IMigrationTransaction> BeginAsync(OwnedContext owner, DbContext db, CancellationToken ct)
    {
        var number = hookDepth == 0 ? Interlocked.Increment(ref begins) : 0;
        if (number > 0 && BeforeBegin is { } hook)
        {
            await RunHookAsync(hook, number);
        }

        owner.EnsureOwner();
        var tenure = (Tenure)owner;
        var started = Stopwatch.StartNew();
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL transaction_timeout = '5s'", ct);
            await db.Database.ExecuteSqlRawAsync(
                "SELECT reeve_cluster.assert_owner({0}, {1}, {2}, {3})", [tenure.Kind, tenure.Key, tenure.Token, tenure.Timeline], ct);
        }
        catch (PostgresException exception) when (exception.SqlState == "RC001")
        {
            await transaction.DisposeAsync();
            throw new OwnershipLostException("The database refused the tenure.", exception);
        }

        return new Fenced(this, number, transaction, started);
    }

    private async Task RunHookAsync(Func<int, Task> hook, int number)
    {
        hookDepth++;
        try
        {
            await hook(number);
        }
        finally
        {
            hookDepth--;
        }
    }

    private sealed class Fenced(DatabaseMigrationFence fence, int number, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction inner, Stopwatch started) : IMigrationTransaction
    {
        public async Task CommitAsync(CancellationToken ct)
        {
            await inner.CommitAsync(ct);
            lock (fence.durations)
            {
                fence.durations.Add(started.Elapsed);
            }

            if (number > 0 && fence.AfterCommit is { } hook)
            {
                await fence.RunHookAsync(hook, number);
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
