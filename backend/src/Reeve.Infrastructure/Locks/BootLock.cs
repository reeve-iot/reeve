using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.EntityFrameworkCore.AdvisoryLocks;

namespace Reeve.Infrastructure.Locks;

public interface IBootLockProvider
{
    Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken = default);
}

public sealed class BootLock : IBootLockProvider
{
    private readonly string _connectionString;

    public BootLock(IConfiguration configuration)
    {
        _connectionString = new NpgsqlConnectionStringBuilder(
            configuration.GetConnectionString("PrimaryDatabase")
            ?? throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured."))
        { Pooling = false }.ConnectionString;
    }

    internal static long KeyOf(string name) =>
        BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ShortenKeepalivesAsync(connection, cancellationToken).ConfigureAwait(false);
            var key = AdvisoryLockKey.FromRaw(KeyOf(name));
            if (await AdvisorySessionLock.TryLockAsync(connection, key, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return new Held(connection, key);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private static async Task ShortenKeepalivesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SET tcp_keepalives_idle = 15; SET tcp_keepalives_interval = 5; SET tcp_keepalives_count = 3", connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // The server frees a session lock only once the backend process has exited, which happens after the client's
    // close returns. Unlocking first frees the key before DisposeAsync returns, so the next replica's try sees it free.
    private sealed class Held(NpgsqlConnection connection, AdvisoryLockKey key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await AdvisorySessionLock.UnlockAsync(connection, key).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                // A broken connection has no session left to hold the key; closing it is all that remains.
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

public static partial class BootLockGate
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    public static async Task RunAsync(
        IBootLockProvider locks,
        string name,
        Func<Task> work,
        ILogger logger,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        await using var held = await WaitAsync(locks, name, logger, time, cancellationToken).ConfigureAwait(false);
        await work().ConfigureAwait(false);
    }

    private static async Task<IAsyncDisposable> WaitAsync(
        IBootLockProvider locks, string name, ILogger logger, TimeProvider time, CancellationToken cancellationToken)
    {
        long? logged = null;
        while (true)
        {
            if (await locks.TryAcquireAsync(name, cancellationToken).ConfigureAwait(false) is { } held)
            {
                return held;
            }

            if (logged is not { } last || time.GetElapsedTime(last) >= LogInterval)
            {
                LogHeldElsewhere(logger, name);
                logged = time.GetTimestamp();
            }

            await Task.Delay(Interval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Another replica holds the start lock {Name}; waiting until it is free.")]
    private static partial void LogHeldElsewhere(ILogger logger, string name);
}
