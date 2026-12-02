using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Tests.Shared;

internal sealed partial class InMemoryObjectStorage(long maxObjectSizeBytes = 50L * 1024 * 1024, int maxBytesPerRead = int.MaxValue, TimeProvider? timeProvider = null) : IObjectStorage
{
    private readonly object gate = new();
    private readonly Dictionary<string, Stored> objects = [];
    private readonly List<ThrottledStream> opened = [];
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private Exception? nextFailure;
    private int openListings;

    public ObjectStorageLimits Limits { get; } = new(maxObjectSizeBytes);

    public IReadOnlyList<ThrottledStream> OpenedStreams
    {
        get
        {
            lock (gate)
            {
                return opened.ToList();
            }
        }
    }

    public int OpenListings => Volatile.Read(ref openListings);

    public IReadOnlyList<string> Keys
    {
        get
        {
            lock (gate)
            {
                return objects.Keys.Order(StringComparer.Ordinal).ToList();
            }
        }
    }

    public void FailNext(Exception exception)
    {
        lock (gate)
        {
            nextFailure = exception;
        }
    }

    public void Seed(string key, byte[] data, bool sensitive = false)
    {
        ValidateKey(key);
        lock (gate)
        {
            Store(key, data, sensitive);
        }
    }

    public byte[]? Peek(string key)
    {
        lock (gate)
        {
            return objects.TryGetValue(key, out var stored) ? stored.Data : null;
        }
    }

    public bool? SensitiveOf(string key)
    {
        lock (gate)
        {
            return objects.TryGetValue(key, out var stored) ? stored.Sensitive : null;
        }
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        lock (gate)
        {
            return Task.FromResult(objects.ContainsKey(key));
        }
    }

    public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        lock (gate)
        {
            return Task.FromResult(objects.TryGetValue(key, out var stored) ? stored.Metadata(key) : null);
        }
    }

    public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        return Task.FromResult(Peek(key)?.ToArray());
    }

    public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        EnsureWithinCap(data.Length);
        lock (gate)
        {
            Store(key, data.ToArray(), options?.Sensitive ?? false);
        }

        return Task.CompletedTask;
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        lock (gate)
        {
            if (!objects.TryGetValue(key, out var stored))
            {
                return Task.FromResult<Stream?>(null);
            }

            var stream = new ThrottledStream(stored.Data, maxBytesPerRead);
            opened.Add(stream);
            return Task.FromResult<Stream?>(stream);
        }
    }

    public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        if (sizeHint is { } hint)
        {
            EnsureWithinCap(hint);
        }

        using var collected = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            EnsureWithinCap(collected.Length + read);
            collected.Write(buffer, 0, read);
        }

        lock (gate)
        {
            Store(key, collected.ToArray(), options?.Sensitive ?? false);
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ThrowIfFailing();
        ValidateKey(key);
        lock (gate)
        {
            return Task.FromResult(objects.Remove(key));
        }
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        Interlocked.Increment(ref openListings);
        try
        {
            ThrowIfFailing();
            if (!string.IsNullOrEmpty(keyPrefix))
            {
                ValidateKey(keyPrefix);
            }

            string[] keys;
            lock (gate)
            {
                keys = objects.Keys.Where(key => keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
            }

            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();
                yield return key;
                await Task.Yield();
            }
        }
        finally
        {
            Interlocked.Decrement(ref openListings);
        }
    }

    [GeneratedRegex(ObjectStorageLimitDefaults.KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > ObjectStorageLimitDefaults.MaxKeyLength || !KeyRegex().IsMatch(key))
        {
            throw new ArgumentException($"Object key '{key}' does not match the required pattern {ObjectStorageLimitDefaults.KeyPattern}.", nameof(key));
        }
    }

    private void EnsureWithinCap(long size)
    {
        if (size > Limits.MaxObjectSizeBytes)
        {
            throw new ArgumentException($"The object of {size} bytes exceeds the cap of {Limits.MaxObjectSizeBytes} bytes.");
        }
    }

    private void ThrowIfFailing()
    {
        Exception? failure;
        lock (gate)
        {
            failure = nextFailure;
            nextFailure = null;
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    private void Store(string key, byte[] data, bool sensitive)
    {
        var now = time.GetUtcNow();
        var created = objects.TryGetValue(key, out var existing) ? existing.CreatedUtc : now;
        objects[key] = new Stored(data, sensitive, created, now);
    }

    private sealed record Stored(byte[] Data, bool Sensitive, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc)
    {
        public ObjectMetadata Metadata(string key) => new(key, Data.LongLength, CreatedUtc, UpdatedUtc);
    }

    internal sealed class ThrottledStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private readonly MemoryStream inner = new(data, writable: false);

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, Math.Min(count, maxBytesPerRead));

        public override int Read(Span<byte> buffer) =>
            inner.Read(buffer[..Math.Min(buffer.Length, maxBytesPerRead)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(inner.Read(buffer.Span[..Math.Min(buffer.Length, maxBytesPerRead)]));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
