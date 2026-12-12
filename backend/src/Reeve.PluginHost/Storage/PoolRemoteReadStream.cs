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
    private long received;
    private bool complete;
    private Exception? failure;

    public PoolRemoteReadStream(PoolObjectStorage storage, Guid? handleId, long? length, byte[] firstChunk)
    {
        this.storage = storage;
        this.handleId = handleId;
        this.length = length;
        chunk = firstChunk;
        received = firstChunk.Length;
        complete = handleId is null;
    }

    public override bool CanRead => !disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length ?? (complete ? received : throw new NotSupportedException("The storage did not tell the length of this object."));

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

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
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
        if (disposing && handleId is { } open && failure is null)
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
            if (failure is not null)
            {
                throw EarlierFailure(failure);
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
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                RecordFailure(exception);
                throw;
            }
            catch (StorageHandleBusyException busy)
            {
                throw new IOException(busy.Message, busy);
            }
            catch (Exception exception)
            {
                var read = exception as IOException ?? new IOException(exception.Message, exception);
                RecordFailure(read);
                if (ReferenceEquals(read, exception))
                {
                    throw;
                }

                throw read;
            }

            Accept(next);
        }

        return true;
    }

    private static Exception EarlierFailure(Exception recorded) =>
        recorded is StorageStreamClosedException
            ? new StorageStreamClosedException()
            : new IOException("An earlier read of this storage stream failed.", recorded is OperationCanceledException ? null : recorded);

    private void Accept(StorageChunkResponse next)
    {
        chunk = next.Data;
        offset = 0;
        received += next.Data.Length;
        if (next.End)
        {
            handleId = null;
            complete = true;
        }
    }

    private void RecordFailure(Exception recorded)
    {
        failure = recorded;
        handleId = null;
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
