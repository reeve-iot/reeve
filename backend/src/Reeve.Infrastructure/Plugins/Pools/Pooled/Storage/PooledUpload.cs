using System.IO.Pipelines;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;

internal sealed class PooledUpload : IAsyncDisposable, IPooledHandleAbort
{
    public const int PipePauseBytes = 1024 * 1024;

    private readonly Pipe pipe = new(new PipeOptions(
        pauseWriterThreshold: PipePauseBytes,
        resumeWriterThreshold: PipePauseBytes / 2,
        useSynchronizationContext: false));

    private readonly CancellationTokenSource abort = new();
    private readonly Task put;
    private int state;
    private int disposed;

    private PooledUpload(IObjectStorage storage, string key, long? sizeHint, PutOptions options)
    {
        put = RunPutAsync(storage, key, sizeHint, options);
    }

    private enum UploadState
    {
        Open,
        Committing,
        Committed,
        Aborted,
    }

    public static PooledUpload Start(IObjectStorage storage, string key, long? sizeHint, PutOptions options) =>
        new(storage, key, sizeHint, options);

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ThrowUnlessOpen();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abort.Token);
        FlushResult flushed;
        try
        {
            flushed = await pipe.Writer.WriteAsync(data, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsAborted)
        {
            throw Closed();
        }

        if (flushed.IsCompleted)
        {
            await ObservePutAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("The storage stopped reading the upload before it was committed.");
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref state, (int)UploadState.Committing, (int)UploadState.Open) != (int)UploadState.Open)
        {
            throw Closed();
        }

        await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        await ObservePutAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.CompareExchange(ref state, (int)UploadState.Committed, (int)UploadState.Committing);
    }

    public void Abort()
    {
        if (Interlocked.CompareExchange(ref state, (int)UploadState.Aborted, (int)UploadState.Open) == (int)UploadState.Open)
        {
            ObserveCancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!put.IsCompleted)
            {
                Interlocked.Exchange(ref state, (int)UploadState.Aborted);
                await abort.CancelAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await pipe.Writer.CompleteAsync(new OperationCanceledException("The upload was closed before it was committed.")).ConfigureAwait(false);
            try
            {
                await put.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private bool IsAborted => Volatile.Read(ref state) == (int)UploadState.Aborted;

    private void ObserveCancel() =>
        _ = abort.CancelAsync().ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void ThrowUnlessOpen()
    {
        if (Volatile.Read(ref state) != (int)UploadState.Open)
        {
            throw Closed();
        }
    }

    private static PoolCallException Closed() =>
        new(HandleCodes.Unknown, "The upload was closed before it was committed.");

    private async Task ObservePutAsync(CancellationToken cancellationToken)
    {
        try
        {
            await put.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsAborted)
        {
            throw Closed();
        }
    }

    private async Task RunPutAsync(IObjectStorage storage, string key, long? sizeHint, PutOptions options)
    {
        try
        {
            await storage.PutStreamAsync(key, pipe.Reader.AsStream(), sizeHint, options, abort.Token).ConfigureAwait(false);
        }
        finally
        {
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
        }
    }
}
