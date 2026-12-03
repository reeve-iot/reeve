using System.Threading.Channels;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolLogForwarder : IAsyncDisposable
{
    public const int QueueCapacity = 1024;
    public const int BatchSize = 100;
    public const int MaxTextLength = LogWireLimits.MaxTextLength;
    public const int MaxEventNameLength = LogWireLimits.MaxEventNameLength;
    public const int MaxBatchCharacters = 150_000;

    private readonly Guid instanceId;
    private readonly HostCalls calls;
    private readonly TimeProvider timeProvider;
    private readonly Channel<LogEntry> queue;
    private readonly Task loop;
    private int dropped;

    public PoolLogForwarder(Guid instanceId, HostCalls calls, TimeProvider timeProvider)
    {
        this.instanceId = instanceId;
        this.calls = calls;
        this.timeProvider = timeProvider;
        queue = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            _ => Interlocked.Increment(ref dropped));
        loop = InstanceLoops.Run(RunAsync);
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
            await loop.WaitAsync(PoolDeadlines.Call, timeProvider).ConfigureAwait(false);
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
                await calls.OrderedAsync(
                    BaselineTargets.Log,
                    new LogBatch(instanceId, entries, reportedDropped),
                    PoolPluginJson.Default.LogBatch,
                    PoolProtocolJson.Default.PoolEmpty,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Interlocked.Add(ref dropped, reportedDropped + entries.Count);
                if (exception is HostCallFailedException { Code: PoolCallCodes.SessionEnded } or ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }
}
