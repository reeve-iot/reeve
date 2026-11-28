using System.Buffers;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class DatabaseObjectStorageBackend : IDatabaseResidentObjectStorageBackend
{
    private readonly ReeveDbContext _dbContext;
    private readonly ObjectStorageEncryptor _encryptor;
    private readonly BackendCapReader _capReader;
    private readonly TimeProvider _timeProvider;

    public DatabaseObjectStorageBackend(
        ReeveDbContext dbContext,
        ObjectStorageEncryptor encryptor,
        BackendCapReader capReader,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name => "db";

    public IObjectStorageBackend BindTo(ReeveDbContext db) =>
        new DatabaseObjectStorageBackend(db, _encryptor, _capReader, _timeProvider);

    public long MaxObjectSizeBytes => _capReader.GetCap("db");

    public async Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var meta = await _dbContext.ObjectStorageObjects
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

        var row = await _dbContext.ObjectStorageObjects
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
        var existing = await _dbContext.ObjectStorageObjects
            .FirstOrDefaultAsync(e => e.Namespace == ns && e.Key == key, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            _dbContext.ObjectStorageObjects.Add(new ObjectStorageEntity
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

        await _dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var existing = await _dbContext.ObjectStorageObjects
            .FirstOrDefaultAsync(e => e.Namespace == ns && e.Key == key, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return false;
        }

        _dbContext.ObjectStorageObjects.Remove(existing);
        await _dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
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

        IQueryable<ObjectStorageEntity> query = _dbContext.ObjectStorageObjects.AsNoTracking();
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
