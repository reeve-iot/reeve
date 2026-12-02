using System.Threading.Channels;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolLogForwarder : IAsyncDisposable
{
    public const int QueueCapacity = 1024;
    public const int BatchSize = 100;
    public const int MaxTextLength = 4096;
    public const int MaxEventNameLength = 256;
    public const int MaxBatchCharacters = 150_000;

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

    public void Enqueue(LogEntry entry) =>
        queue.Writer.TryWrite(entry with
        {
            EventName = Truncate(entry.EventName, MaxEventNameLength),
            Message = Truncate(entry.Message, MaxTextLength)!,
            Exception = Truncate(entry.Exception, MaxTextLength),
        });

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

    private static string? Truncate(string? text, int limit)
    {
        if (text is null || text.Length <= limit)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..length];
    }

    private async Task RunAsync()
    {
        var reader = queue.Reader;
        LogEntry? carried = null;
        while (carried is not null || await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var entries = new List<LogEntry>(BatchSize);
            var characters = 0;
            while (entries.Count < BatchSize && (carried is not null || reader.TryRead(out carried)))
            {
                var size = carried!.Message.Length + (carried.Exception?.Length ?? 0) + (carried.EventName?.Length ?? 0);
                if (entries.Count > 0 && characters + size > MaxBatchCharacters)
                {
                    break;
                }

                entries.Add(carried);
                characters += size;
                carried = null;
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
            catch (Exception exception)
            {
                Interlocked.Add(ref dropped, reportedDropped + entries.Count);
                if (exception is PoolCallException { Code: PoolCallCodes.SessionEnded })
                {
                    return;
                }
            }
        }
    }
}
