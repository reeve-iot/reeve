using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Channels;
using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperEvaluationQueue : IHelperEvaluationQueue, IDisposable
{
    private readonly Channel<HelperEvaluationRequest> _channel;
    private readonly Counter<long> _dropCounter;

    private long _droppedCount;

    internal long DroppedCount => Interlocked.Read(ref _droppedCount);

    public const int DefaultCapacity = 10_000;

    public HelperEvaluationQueue(IMeterFactory meterFactory, int capacity = DefaultCapacity)
    {
        var meter = meterFactory.Create(HelperMetrics.MeterName);
        _dropCounter = meter.CreateCounter<long>(
            HelperMetrics.EvaluationDroppedTotal,
            description: "Number of helper evaluation requests dropped due to queue overflow.");

        var options = new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = false,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        };
        _channel = Channel.CreateBounded<HelperEvaluationRequest>(options, OnItemDropped);
    }

    private void OnItemDropped(HelperEvaluationRequest _)
    {
        _dropCounter.Add(1);
        Interlocked.Increment(ref _droppedCount);
    }

    public void Enqueue(HelperEvaluationRequest request)
    {
        _channel.Writer.TryWrite(request);
    }

    public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAsync(cancellationToken);

    public int Count => _channel.Reader.Count;

    internal int DrainForTest()
    {
        var drained = 0;
        while (_channel.Reader.TryRead(out _))
        {
            drained++;
        }
        return drained;
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
    }
}
