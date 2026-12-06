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
    public const int DefaultAttempts = 60;

    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(
        IBootLockProvider locks,
        string name,
        Func<Task> work,
        ILogger logger,
        TimeProvider time,
        int attempts = DefaultAttempts,
        TimeSpan? interval = null,
        CancellationToken cancellationToken = default)
    {
        var wait = interval ?? DefaultInterval;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            await using var held = await locks.TryAcquireAsync(name, cancellationToken).ConfigureAwait(false);
            if (held is not null)
            {
                await work().ConfigureAwait(false);
                return;
            }

            LogLockHeldElsewhere(logger, attempt);
            await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
        }

        logger.LogWarning(
            "Could not acquire the database initializer lock; running InitializeAsync unguarded as a fallback.");
        await work().ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Database initializer lock held by another replica (attempt {Attempt}); waiting.")]
    private static partial void LogLockHeldElsewhere(ILogger logger, int attempt);
}
