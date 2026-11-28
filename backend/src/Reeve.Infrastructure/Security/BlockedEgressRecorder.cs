using System.Threading;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Security;

public sealed record BlockedEgressSignal(
    string Host,
    int? Port,
    string? Scheme,
    string? ResolvedIp,
    string Reason,
    string Subsystem,
    string? PluginTypeId,
    Guid? PluginInstanceId,
    Guid? WorkflowExecutionId,
    Guid? ActorUserId);

public interface IBlockedEgressRecorder
{
    void Record(BlockedEgressSignal signal);
}

public sealed class BlockedEgressRecorder : IBlockedEgressRecorder
{
    private readonly Channel<BlockedEgressSignal> _channel;
    private long _droppedCount;

    public BlockedEgressRecorder(IOptions<EgressLogOptions> options)
    {
        var channelOptions = new BoundedChannelOptions(options.Value.ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        };
        _channel = Channel.CreateBounded<BlockedEgressSignal>(channelOptions, OnItemDropped);
    }

    internal ChannelReader<BlockedEgressSignal> Reader => _channel.Reader;

    internal long DroppedCount => Interlocked.Read(ref _droppedCount);

    public void Record(BlockedEgressSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        _channel.Writer.TryWrite(signal);
    }

    private void OnItemDropped(BlockedEgressSignal _) => Interlocked.Increment(ref _droppedCount);
}
