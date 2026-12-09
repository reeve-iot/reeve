namespace Reeve.PluginHost.Protocol.Tests;

public sealed class ObservedStream(Stream inner) : Stream
{
    private readonly object gate = new();
    private readonly List<(long Bytes, TaskCompletionSource Signal)> waiters = [];
    private long bytesRead;
    private long bytesAtLatestReadStart;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public long BytesRead
    {
        get
        {
            lock (gate)
            {
                return bytesRead;
            }
        }
    }

    public Task WhenReadStartedAfter(long bytes)
    {
        lock (gate)
        {
            if (bytesAtLatestReadStart >= bytes)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((bytes, signal));
            return signal.Task;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            bytesAtLatestReadStart = bytesRead;
            foreach (var waiter in waiters.Where(waiter => waiter.Bytes <= bytesRead).ToList())
            {
                waiters.Remove(waiter);
                waiter.Signal.SetResult();
            }
        }

        var read = await inner.ReadAsync(buffer, cancellationToken);
        lock (gate)
        {
            bytesRead += read;
        }

        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
