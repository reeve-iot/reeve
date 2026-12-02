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
    private readonly TaskCompletionSource putCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IObjectStorage storage;
    private readonly string key;
    private readonly long? sizeHint;
    private readonly PutOptions options;
    private int state;
    private int disposed;
    private int startState;

    private PooledUpload(IObjectStorage storage, string key, long? sizeHint, PutOptions options)
    {
        this.storage = storage;
        this.key = key;
        this.sizeHint = sizeHint;
        this.options = options;
    }

    private enum UploadState
    {
        Open,
        Committing,
        Committed,
        Aborted,
    }

    private enum StartState
    {
        NotStarted,
        Started,
        Refused,
    }

    private Task Put => putCompletion.Task;

    public static PooledUpload Create(IObjectStorage storage, string key, long? sizeHint, PutOptions options) =>
        new(storage, key, sizeHint, options);

    public void Start()
    {
        if (Volatile.Read(ref state) != (int)UploadState.Open
            || Interlocked.CompareExchange(ref startState, (int)StartState.Started, (int)StartState.NotStarted) != (int)StartState.NotStarted)
        {
            return;
        }

        _ = RunPutAsync();
    }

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

        if (Interlocked.CompareExchange(ref startState, (int)StartState.Refused, (int)StartState.NotStarted) == (int)StartState.NotStarted)
        {
            Interlocked.Exchange(ref state, (int)UploadState.Aborted);
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await pipe.Writer.CompleteAsync(new OperationCanceledException("The upload was closed before it was committed.")).ConfigureAwait(false);
            putCompletion.TrySetCanceled();
            return;
        }

        try
        {
            if (!Put.IsCompleted)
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
                await Put.ConfigureAwait(false);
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
            await Put.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsAborted)
        {
            throw Closed();
        }
    }

    private async Task RunPutAsync()
    {
        Exception? failure = null;
        try
        {
            await storage.PutStreamAsync(key, pipe.Reader.AsStream(), sizeHint, options, abort.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        await pipe.Reader.CompleteAsync().ConfigureAwait(false);
        switch (failure)
        {
            case null:
                putCompletion.TrySetResult();
                break;
            case OperationCanceledException canceled:
                putCompletion.TrySetCanceled(canceled.CancellationToken);
                break;
            default:
                putCompletion.TrySetException(failure);
                break;
        }
    }
}
