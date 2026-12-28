using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class DatabaseObjectStorageBackend : IObjectStorageBackend
{
    private readonly ReeveDbContext _callerContext;
    private readonly IServiceScopeFactory? _scopes;
    private readonly ObjectStorageEncryptor _encryptor;
    private readonly BackendCapReader _capReader;
    private readonly TimeProvider _timeProvider;

    public DatabaseObjectStorageBackend(
        ReeveDbContext callerContext,
        IServiceScopeFactory scopes,
        ObjectStorageEncryptor encryptor,
        BackendCapReader capReader,
        TimeProvider? timeProvider = null)
        : this(callerContext, encryptor, capReader, timeProvider)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    }

    internal DatabaseObjectStorageBackend(
        ReeveDbContext callerContext,
        ObjectStorageEncryptor encryptor,
        BackendCapReader capReader,
        TimeProvider? timeProvider = null)
    {
        _callerContext = callerContext ?? throw new ArgumentNullException(nameof(callerContext));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name => "db";

    public long MaxObjectSizeBytes => _capReader.GetCap("db");

    public async Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        await using var scope = OwnScope();
        var meta = await ContextOf(scope).ObjectStorageObjects
            .AsNoTracking()
            .Where(e => e.Namespace == ns && e.Key == key)
            .Select(e => new { e.SizeBytes, e.CreatedUtc, e.UpdatedUtc })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return meta is null
            ? null
            : new ObjectMetadata(key, meta.SizeBytes, meta.CreatedUtc, meta.UpdatedUtc);
    }

    public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        await using var scope = OwnScope();
        var row = await ContextOf(scope).ObjectStorageObjects
            .AsNoTracking()
            .Where(e => e.Namespace == ns && e.Key == key)
            .Select(e => new { e.Data, e.Sensitive })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var plaintext = row.Sensitive ? _encryptor.Decrypt(row.Data) : row.Data;
        return new MemoryStream(plaintext, writable: false);
    }

    public async Task<bool> CopyToAsync(string ns, string key, Stream destination, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(destination);

        await using var scope = OwnScope();
        var db = ContextOf(scope);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = SelectData(db, ns, key);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return false;
            }

            await CopyDataAsync(reader, destination, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(data);

        var cap = MaxObjectSizeBytes;
        if (size is { } hint)
        {
            ObjectStorageKeyValidator.ValidateSize(hint, cap, nameof(size));
        }

        var plaintext = await ReadCappedAsync(data, size, cap, ct).ConfigureAwait(false);
        var sizeBytes = plaintext.Length;
        var payload = sensitive ? _encryptor.Encrypt(plaintext) : plaintext;

        var now = _timeProvider.GetUtcNow();
        await using var scope = OwnScope();
        var db = ContextOf(scope);
        var existing = await db.ObjectStorageObjects
            .FirstOrDefaultAsync(e => e.Namespace == ns && e.Key == key, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            db.ObjectStorageObjects.Add(new ObjectStorageEntity
            {
                Namespace = ns,
                Key = key,
                Data = payload,
                SizeBytes = sizeBytes,
                Sensitive = sensitive,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }
        else
        {
            existing.Data = payload;
            existing.SizeBytes = sizeBytes;
            existing.Sensitive = sensitive;
            existing.UpdatedUtc = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        await using var scope = OwnScope();
        var db = ContextOf(scope);
        var existing = await db.ObjectStorageObjects
            .FirstOrDefaultAsync(e => e.Namespace == ns && e.Key == key, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return false;
        }

        db.ObjectStorageObjects.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
        string? ns = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (ns is not null)
        {
            ObjectStorageKeyValidator.ValidateNamespace(ns);
        }

        await using var scope = OwnScope();
        IQueryable<ObjectStorageEntity> query = ContextOf(scope).ObjectStorageObjects.AsNoTracking();
        if (ns is not null)
        {
            query = query.Where(e => e.Namespace == ns);
        }

        var rows = query
            .OrderBy(e => e.Namespace)
            .ThenBy(e => e.Key)
            .Select(e => new { e.Namespace, e.Key, e.SizeBytes, e.Sensitive });

        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
        {
            yield return (row.Namespace, row.Key, row.SizeBytes, row.Sensitive);
        }
    }

    private AsyncServiceScope? OwnScope() =>
        _callerContext.Database.CurrentTransaction is null ? _scopes?.CreateAsyncScope() : null;

    private ReeveDbContext ContextOf(AsyncServiceScope? own) =>
        own?.ServiceProvider.GetRequiredService<ReeveDbContext>() ?? _callerContext;

    private static DbCommand SelectData(ReeveDbContext db, string ns, string key)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "select sensitive, data from core.object_storage where namespace = @ns and key = @key";
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
        AddParameter(command, "ns", ns);
        AddParameter(command, "key", key);
        return command;
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task CopyDataAsync(DbDataReader reader, Stream destination, CancellationToken ct)
    {
        if (await reader.GetFieldValueAsync<bool>(0, ct).ConfigureAwait(false))
        {
            var blob = await reader.GetFieldValueAsync<byte[]>(1, ct).ConfigureAwait(false);
            await destination.WriteAsync(_encryptor.Decrypt(blob), ct).ConfigureAwait(false);
            return;
        }

        await using var data = reader.GetStream(1);
        await data.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadCappedAsync(Stream source, long? sizeHint, long cap, CancellationToken ct)
    {
        const int BufferSize = 81920;

        var capacityHint = sizeHint is { } hint && hint <= cap
            ? (int)Math.Min(hint, int.MaxValue)
            : 0;
        using var output = new MemoryStream(capacityHint);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                if (total > cap)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(source),
                        total,
                        $"Object payload exceeds the maximum of {cap} bytes.");
                }

                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return output.ToArray();
    }
}
