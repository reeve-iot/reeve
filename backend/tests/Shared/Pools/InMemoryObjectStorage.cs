using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Tests.Shared;

internal sealed partial class InMemoryObjectStorage(long maxObjectSizeBytes = 50L * 1024 * 1024, int maxBytesPerRead = int.MaxValue, TimeProvider? timeProvider = null) : IObjectStorage
{
    private readonly object gate = new();
    private readonly Dictionary<string, Stored> objects = [];
    private readonly List<ThrottledStream> opened = [];
    private readonly List<PutRecord> puts = [];
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private Exception? nextFailure;
    private TaskCompletionSource? putReadGate;
    private TaskCompletionSource? putStoreGate;
    private Exception? putReadFailure;
    private int openListings;
    private readonly TaskCompletionSource secondListingDisposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int listingDisposals;
    private readonly TaskCompletionSource listingDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    public IReadOnlyList<PutRecord> Puts
    {
        get
        {
            lock (gate)
            {
                return puts.ToList();
            }
        }
    }

    public void HoldPutStores(TaskCompletionSource storeGate) => Volatile.Write(ref putStoreGate, storeGate);

    public void FailNextPutRead(Exception exception) => Volatile.Write(ref putReadFailure, exception);

    public void HoldPutReads(TaskCompletionSource readGate) => Volatile.Write(ref putReadGate, readGate);

    public int OpenListings => Volatile.Read(ref openListings);

    public int ListingDisposals => Volatile.Read(ref listingDisposals);

    public Task SecondListingDisposal => secondListingDisposal.Task;

    public Task ListingDisposed => listingDisposed.Task;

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
        var record = new PutRecord(key, ct);
        lock (gate)
        {
            puts.Add(record);
        }

        try
        {
            ThrowIfFailing();
            ValidateKey(key);
            if (sizeHint is { } hint)
            {
                EnsureWithinCap(hint);
            }

            var held = Volatile.Read(ref putReadGate);
            if (held is not null)
            {
                record.ReadHeldSource.TrySetResult();
                await held.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            using var collected = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                var readFailure = Interlocked.Exchange(ref putReadFailure, null);
                if (readFailure is not null)
                {
                    throw readFailure;
                }

                EnsureWithinCap(collected.Length + read);
                collected.Write(buffer, 0, read);
            }

            record.SourceEndedSource.TrySetResult();
            var storeGate = Volatile.Read(ref putStoreGate);
            if (storeGate is not null)
            {
                await storeGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            ThrowIfFailing();
            lock (gate)
            {
                Store(key, collected.ToArray(), options?.Sensitive ?? false);
            }
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);
            record.EndedSource.TrySetResult();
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

    public IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, CancellationToken ct = default) =>
        new CountingEnumerable(Enumerate(keyPrefix, ct), () =>
        {
            if (Interlocked.Increment(ref listingDisposals) >= 2)
            {
                secondListingDisposal.TrySetResult();
            }

            listingDisposed.TrySetResult();
        });

    private async IAsyncEnumerable<string> Enumerate(string? keyPrefix, [EnumeratorCancellation] CancellationToken ct)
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

    private sealed class CountingEnumerable(IAsyncEnumerable<string> inner, Action disposed) : IAsyncEnumerable<string>
    {
        public IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Counting(inner.GetAsyncEnumerator(cancellationToken), disposed);

        private sealed class Counting(IAsyncEnumerator<string> inner, Action disposed) : IAsyncEnumerator<string>
        {
            public string Current => inner.Current;

            public ValueTask<bool> MoveNextAsync() => inner.MoveNextAsync();

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                disposed();
            }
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
            throw new ArgumentOutOfRangeException(nameof(size), size, $"Object size {size} bytes exceeds the maximum of {Limits.MaxObjectSizeBytes} bytes.");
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

    internal sealed class PutRecord(string key, CancellationToken token)
    {
        internal TaskCompletionSource ReadHeldSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource SourceEndedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource EndedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Key { get; } = key;

        public CancellationToken Token { get; } = token;

        public Task ReadHeld => ReadHeldSource.Task;

        public Task SourceEnded => SourceEndedSource.Task;

        public Task Ended => EndedSource.Task;
    }

    internal sealed class ThrottledStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private readonly MemoryStream inner = new(data, writable: false);
        private readonly TaskCompletionSource disposedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource secondDisposeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposeCalls;
        private Exception? nextReadFailure;
        private TaskCompletionSource? readGate;

        public bool Disposed => DisposeCalls > 0;

        public int DisposeCalls => Volatile.Read(ref disposeCalls);

        public Task DisposedSignal => disposedSignal.Task;

        public Task SecondDisposeSignal => secondDisposeSignal.Task;

        public Task ReadStarted => readStarted.Task;

        public void FailNextRead(Exception exception) => Volatile.Write(ref nextReadFailure, exception);

        public void HoldReads(TaskCompletionSource gate) => Volatile.Write(ref readGate, gate);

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
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            return inner.Read(buffer[..Math.Min(buffer.Length, maxBytesPerRead)]);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            var failure = Interlocked.Exchange(ref nextReadFailure, null);
            if (failure is not null)
            {
                throw failure;
            }

            var gate = Volatile.Read(ref readGate);
            if (gate is not null)
            {
                readStarted.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            ThrowIfDisposed();
            return inner.Read(buffer.Span[..Math.Min(buffer.Length, maxBytesPerRead)]);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Increment(ref disposeCalls) >= 2)
            {
                secondDisposeSignal.TrySetResult();
            }

            disposedSignal.TrySetResult();
            base.Dispose(disposing);
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Disposed, this);
    }
}
