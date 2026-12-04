using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Types;

internal sealed partial class PoolTriggerArm(ITriggerPlugin trigger, CancellationTokenSource lifetime, ILogger logger) : IAsyncDisposable
{
    private readonly object gate = new();
    private Task? stopping;
    private Task? cancelling;
    private bool disposed;

    public CancellationToken Lifetime => lifetime.Token;

    public Task CancelLifetime()
    {
        lock (gate)
        {
            return cancelling ??= Task.Run(CancelLifetimeAsync);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        CancelLifetime();
        return StopOnce(cancellationToken, out _).WaitAsync(cancellationToken);
    }

    public async ValueTask AbandonAsync()
    {
        if (!TryMarkDisposed())
        {
            return;
        }

        var cancelled = CancelLifetime();
        await DisposeTriggerAsync().ConfigureAwait(false);
        await cancelled.ConfigureAwait(false);
        lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (!TryMarkDisposed())
        {
            return;
        }

        var cancelled = CancelLifetime();
        var stop = StopOnce(CancellationToken.None, out var startedHere);
        try
        {
            await stop.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (startedHere)
            {
                LogStopFailed(logger, exception);
            }
        }

        await DisposeTriggerAsync().ConfigureAwait(false);
        await cancelled.ConfigureAwait(false);
        lifetime.Dispose();
    }

    private bool TryMarkDisposed()
    {
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            disposed = true;
            return true;
        }
    }

    private Task StopOnce(CancellationToken cancellationToken, out bool startedHere)
    {
        TaskCompletionSource? owner = null;
        Task task;
        lock (gate)
        {
            if (stopping is null)
            {
                owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stopping = owner.Task;
            }

            task = stopping;
        }

        startedHere = owner is not null;
        if (owner is not null)
        {
            _ = RunStopAsync(owner, cancellationToken);
        }

        return task;
    }

    private async Task RunStopAsync(TaskCompletionSource owner, CancellationToken cancellationToken)
    {
        try
        {
            await trigger.StopAsync(cancellationToken).ConfigureAwait(false);
            owner.SetResult();
        }
        catch (Exception exception)
        {
            owner.SetException(exception);
        }
    }

    private async Task DisposeTriggerAsync()
    {
        try
        {
            await trigger.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception);
        }
    }

    private async Task CancelLifetimeAsync()
    {
        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCancelFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the trigger of the binding failed when its scope closed.")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the trigger of the binding failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cancelling the lifetime token of the trigger of the binding failed.")]
    private static partial void LogCancelFailed(ILogger logger, Exception exception);
}
