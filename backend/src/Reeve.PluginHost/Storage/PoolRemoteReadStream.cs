using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Storage;

internal sealed class PoolRemoteReadStream : Stream
{
    private readonly PoolObjectStorage storage;
    private readonly long? length;
    private Guid? handleId;
    private byte[] chunk;
    private int offset;
    private long position;
    private bool disposed;
    private bool failed;

    public PoolRemoteReadStream(PoolObjectStorage storage, Guid? handleId, long? length, byte[] firstChunk)
    {
        this.storage = storage;
        this.handleId = handleId;
        this.length = length;
        chunk = firstChunk;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length ?? throw new NotSupportedException("The storage did not tell the length of this object.");

    public override long Position
    {
        get => position;
        set => throw new NotSupportedException("This stream cannot seek.");
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0 || !await EnsureChunkAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        return Take(buffer.Span);
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0 || !EnsureChunkAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult())
        {
            return 0;
        }

        return Take(buffer);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("This stream cannot seek.");

    public override void SetLength(long value) => throw new NotSupportedException("This stream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("This stream is read-only.");

    protected override void Dispose(bool disposing)
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (disposing && handleId is { } open && !failed)
        {
            handleId = null;
            storage.CloseInBackground(open);
        }

        base.Dispose(disposing);
    }

    private async ValueTask<bool> EnsureChunkAsync(CancellationToken cancellationToken)
    {
        while (offset >= chunk.Length)
        {
            if (failed)
            {
                throw new IOException(PoolStorageFaults.ClosedStreamMessage);
            }

            if (handleId is not { } open)
            {
                return false;
            }

            StorageChunkResponse next;
            try
            {
                next = await storage.ReadNextAsync(open, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                failed = true;
                handleId = null;
                throw;
            }

            chunk = next.Data;
            offset = 0;
            if (next.End)
            {
                handleId = null;
            }
        }

        return true;
    }

    private int Take(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, chunk.Length - offset);
        chunk.AsSpan(offset, count).CopyTo(buffer);
        offset += count;
        position += count;
        return count;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
