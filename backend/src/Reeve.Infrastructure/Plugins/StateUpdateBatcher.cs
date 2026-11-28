using System.Threading.Channels;

namespace Reeve.Infrastructure.Plugins;

internal sealed class StateUpdateBatcher<T>(ChannelReader<T> reader, int maxBatchSize, TimeSpan window, TimeProvider time)
{
    public async Task ReadAsync(List<T> batch, CancellationToken cancellationToken, bool waitForFirst = true)
    {
        if (waitForFirst) batch.Add(await reader.ReadAsync(cancellationToken));
        Drain(batch);
        if (batch.Count == 0) return;

        if (batch.Count >= maxBatchSize || window <= TimeSpan.Zero) return;

        await Task.Delay(window, time, cancellationToken);
        Drain(batch);
    }

    private void Drain(List<T> batch)
    {
        while (batch.Count < maxBatchSize && reader.TryRead(out var item))
        {
            batch.Add(item);
        }
    }
}
