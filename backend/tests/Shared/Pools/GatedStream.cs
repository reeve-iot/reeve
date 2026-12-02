namespace Reeve.PluginHost.Protocol.Tests;

public sealed class GatedStream(Stream inner) : Stream
{
    private Hold? armed;
    private Hold? current;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public Task HoldNextWrite()
    {
        var hold = new Hold(NewSignal(), NewSignal());
        current = hold;
        Volatile.Write(ref armed, hold);
        return hold.Entered.Task;
    }

    public bool IsHolding => current is { } hold && hold.Entered.Task.IsCompleted && !hold.Release.Task.IsCompleted;

    public void ReleaseHeldWrite() => current!.Release.SetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref armed, null) is { } hold)
        {
            hold.Entered.SetResult();
            await hold.Release.Task;
        }

        await inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Hold(TaskCompletionSource Entered, TaskCompletionSource Release);
}
