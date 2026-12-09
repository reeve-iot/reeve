namespace Reeve.PluginHost.Protocol.Session;

internal sealed class FrameCountingStream(Stream inner) : Stream
{
    private long bytesOfUnfinishedFrame;

    public long BytesOfUnfinishedFrame => Interlocked.Read(ref bytesOfUnfinishedFrame);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public void FrameFinished() => Interlocked.Exchange(ref bytesOfUnfinishedFrame, 0);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref bytesOfUnfinishedFrame, read);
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
