using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed partial class PooledSignalSink : IAsyncDisposable
{
    public const int MaxQueued = 256;

    private readonly ICameraSignalSink inner;
    private readonly Guid subjectId;
    private readonly ILogger logger;
    private readonly Channel<CameraSignal> queue = Channel.CreateUnbounded<CameraSignal>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource pumpCancel;
    private readonly Lock gate = new();
    private readonly CancellationTokenRegistration registration;
    private int queued;
    private bool accepting = true;
    private bool activated;
    private bool disposed;
    private bool warned;
    private bool pumpEnded;

    public PooledSignalSink(ICameraSignalSink inner, PooledBinding binding, TimeProvider timeProvider, ILogger logger)
    {
        this.inner = inner;
        this.logger = logger;
        subjectId = binding.SubjectId;
        pumpCancel = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
        registration = binding.Ended.Register(EndForLoss);
    }

    public void Offer(CameraSignal signal)
    {
        var drop = false;
        var firstDrop = false;
        lock (gate)
        {
            if (!accepting)
            {
                return;
            }

            if (queued >= MaxQueued)
            {
                drop = true;
                firstDrop = !warned;
                warned = true;
            }
            else
            {
                queued++;
                queue.Writer.TryWrite(signal);
            }
        }

        if (drop && firstDrop)
        {
            LogDropped(logger, subjectId, MaxQueued);
        }
    }

    public bool Activate()
    {
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            if (activated)
            {
                return true;
            }

            activated = true;
        }

        _ = Task.Run(PumpAsync, CancellationToken.None);
        return true;
    }

    public void EndForLoss()
    {
        lock (gate)
        {
            if (!accepting)
            {
                return;
            }

            accepting = false;
            queued++;
            queue.Writer.TryWrite(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown));
            queue.Writer.TryComplete();
        }
    }

    public ValueTask DisposeAsync()
    {
        bool wasActivated;
        lock (gate)
        {
            if (disposed)
            {
                return ValueTask.CompletedTask;
            }

            disposed = true;
            accepting = false;
            wasActivated = activated;
            if (wasActivated && !pumpEnded)
            {
                pumpCancel.CancelAfter(PooledWebRtcSession.CloseBound);
            }
        }

        registration.Dispose();
        queue.Writer.TryComplete();
        if (!wasActivated)
        {
            pumpCancel.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task PumpAsync()
    {
        var token = pumpCancel.Token;
        try
        {
            await foreach (var signal in queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                lock (gate)
                {
                    queued--;
                }

                try
                {
                    await inner.RaiseAsync(signal, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    LogRaiseFailed(logger, exception, subjectId);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                pumpEnded = true;
            }

            pumpCancel.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A WebRTC session of the plugin instance {InstanceId:N} has {MaxQueued} signals waiting for its viewer; a signal is dropped while the queue is full, and the drops after this one are not logged.")]
    private static partial void LogDropped(ILogger logger, Guid instanceId, int maxQueued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The viewer of a WebRTC session of the plugin instance {InstanceId:N} failed to take a signal; the session goes on.")]
    private static partial void LogRaiseFailed(ILogger logger, Exception exception, Guid instanceId);
}
