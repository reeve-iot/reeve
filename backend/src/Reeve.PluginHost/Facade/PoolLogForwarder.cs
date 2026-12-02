using System.Threading.Channels;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolLogForwarder : IAsyncDisposable
{
    public const int QueueCapacity = 1024;
    public const int BatchSize = 100;

    private readonly Guid instanceId;
    private readonly IPoolCaller host;
    private readonly TimeProvider timeProvider;
    private readonly Channel<LogEntry> queue;
    private readonly Task loop;
    private int dropped;

    public PoolLogForwarder(Guid instanceId, IPoolCaller host, TimeProvider timeProvider)
    {
        this.instanceId = instanceId;
        this.host = host;
        this.timeProvider = timeProvider;
        queue = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            _ => Interlocked.Increment(ref dropped));
        loop = Task.Run(RunAsync);
    }

    public void Enqueue(LogEntry entry) => queue.Writer.TryWrite(entry);

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        try
        {
            await loop.WaitAsync(PoolHostServices.CallDeadline, timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private async Task RunAsync()
    {
        var reader = queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var entries = new List<LogEntry>(BatchSize);
            while (entries.Count < BatchSize && reader.TryRead(out var entry))
            {
                entries.Add(entry);
            }

            var reportedDropped = Interlocked.Exchange(ref dropped, 0);
            try
            {
                await host.CallAsync(
                    HostTargets.Log,
                    new LogBatch(instanceId, entries, reportedDropped),
                    PoolPluginJson.Default.LogBatch,
                    PoolProtocolJson.Default.PoolEmpty,
                    PoolHostServices.OptionsFor(instanceId),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (PoolCallException exception)
            {
                Interlocked.Add(ref dropped, reportedDropped + entries.Count);
                if (exception.Code == PoolCallCodes.SessionEnded)
                {
                    return;
                }
            }
        }
    }
}
