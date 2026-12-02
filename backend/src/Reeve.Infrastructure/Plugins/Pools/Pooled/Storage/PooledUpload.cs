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
    private int aborted;
    private int disposed;

    private PooledUpload(IObjectStorage storage, string key, long? sizeHint, PutOptions options)
    {
        put = RunPutAsync(storage, key, sizeHint, options);
    }

    public static PooledUpload Start(IObjectStorage storage, string key, long? sizeHint, PutOptions options) =>
        new(storage, key, sizeHint, options);

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ThrowIfAborted();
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
        ThrowIfAborted();
        await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        await ObservePutAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Abort()
    {
        if (Interlocked.Exchange(ref aborted, 1) == 0)
        {
            _ = abort.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (!put.IsCompleted)
        {
            Interlocked.Exchange(ref aborted, 1);
            await abort.CancelAsync().ConfigureAwait(false);
            await pipe.Writer.CompleteAsync(new OperationCanceledException("The upload was closed before it was committed.")).ConfigureAwait(false);
        }

        try
        {
            await put.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private bool IsAborted => Volatile.Read(ref aborted) != 0;

    private static PoolCallException Closed() =>
        new(HandleCodes.Unknown, "The upload was closed before it was committed.");

    private void ThrowIfAborted()
    {
        if (IsAborted)
        {
            throw Closed();
        }
    }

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
