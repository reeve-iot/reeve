using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.EntityFrameworkCore.AdvisoryLocks;

namespace Reeve.Infrastructure.Locks;

public interface ISessionLocks
{
    Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken = default);
}

public sealed class SessionLocks : ISessionLocks
{
    private readonly string _connectionString;

    public SessionLocks(IConfiguration configuration)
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
