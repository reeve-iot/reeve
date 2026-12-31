using System.Threading.Channels;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed class SerialQueue<T> : IDisposable
{
    private readonly Channel<T> items = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource ended = new();

    public SerialQueue(Func<T, CancellationToken, Task> handle, Action<T, Exception> failed)
    {
        Ended = ended.Token;
        ThreadPool.UnsafeQueueUserWorkItem(state => _ = ReadAsync(handle, failed), null);
    }

    public CancellationToken Ended { get; }

    public void Add(T item) => items.Writer.TryWrite(item);

    public void Dispose()
    {
        if (!items.Writer.TryComplete())
        {
            return;
        }

        ended.Cancel();
        ended.Dispose();
    }

    private async Task ReadAsync(Func<T, CancellationToken, Task> handle, Action<T, Exception> failed)
    {
        await foreach (var item in items.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (Ended.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await handle(item, Ended).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (!Ended.IsCancellationRequested)
                {
                    failed(item, exception);
                }
            }
        }
    }
}
