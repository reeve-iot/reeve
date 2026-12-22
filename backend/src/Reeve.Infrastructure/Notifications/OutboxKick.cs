using System.Threading.Channels;
using Reeve.Application.Notifications;

namespace Reeve.Infrastructure.Notifications;

public sealed class OutboxKick : IOutboxKick
{
    private readonly Channel<bool> signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Kick() => signal.Writer.TryWrite(true);

    internal async Task WaitAsync(CancellationToken cancellationToken) =>
        await signal.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
}
