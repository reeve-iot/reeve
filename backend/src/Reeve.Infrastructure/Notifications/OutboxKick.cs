using System.Threading.Channels;
using Reeve.Application.Notifications;

namespace Reeve.Infrastructure.Notifications;

public sealed class OutboxKick : IOutboxKick
{
    private readonly Channel<bool> signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private int kicked;

    public void Kick()
    {
        Volatile.Write(ref kicked, 1);
        signal.Writer.TryWrite(true);
    }

    internal void Tick() => signal.Writer.TryWrite(true);

    internal async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        await signal.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return Interlocked.Exchange(ref kicked, 0) == 1;
    }
}
