using System.Buffers;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;

internal sealed class StorageHostEndpoints(HostEndpoints endpoints, PooledHandles handles) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var json = PoolStorageJson.Default;
        var instance = PoolPluginJson.Default.InstanceRef;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        endpoints.Handle(session, replicaId, StorageTargets.Exists, json.StorageKeyRequest, json.StorageFlagResponse, request => request.InstanceId, ExistsAsync);
        endpoints.Handle(session, replicaId, StorageTargets.Metadata, json.StorageKeyRequest, json.StorageMetadataResponse, request => request.InstanceId, MetadataAsync);
        endpoints.Handle(session, replicaId, StorageTargets.Delete, json.StorageKeyRequest, json.StorageFlagResponse, request => request.InstanceId, DeleteAsync);
        endpoints.Handle(session, replicaId, StorageTargets.Limits, instance, json.StorageLimitsResponse, request => request.InstanceId, LimitsAsync);
        endpoints.Handle(session, replicaId, StorageTargets.Put, json.StoragePutRequest, empty, request => request.InstanceId, PutAsync);
        endpoints.Handle(session, replicaId, StorageTargets.WriteOpen, json.StorageWriteOpenRequest, json.StorageWriteOpenResponse, request => request.InstanceId, WriteOpenAsync);
        endpoints.Handle(session, replicaId, StorageTargets.WriteChunk, json.StorageWriteChunkRequest, empty, request => request.InstanceId, WriteChunkAsync);
        endpoints.Handle(session, replicaId, StorageTargets.WriteCommit, json.StorageHandleRequest, empty, request => request.InstanceId, WriteCommitAsync);
        endpoints.Handle(session, replicaId, StorageTargets.ReadOpen, json.StorageKeyRequest, json.StorageReadOpenResponse, request => request.InstanceId, ReadOpenAsync);
        endpoints.Handle(session, replicaId, StorageTargets.ReadNext, json.StorageHandleRequest, json.StorageChunkResponse, request => request.InstanceId, ReadNextAsync);
        endpoints.Handle(session, replicaId, StorageTargets.ListOpen, json.StorageListOpenRequest, json.StorageListResponse, request => request.InstanceId, ListOpenAsync);
        endpoints.Handle(session, replicaId, StorageTargets.ListNext, json.StorageHandleRequest, json.StorageListResponse, request => request.InstanceId, ListNextAsync);
        endpoints.Handle(session, replicaId, StorageTargets.Close, json.StorageHandleRequest, empty, request => request.InstanceId, CloseAsync);
    }

    private static IObjectStorage StorageOf(PooledBinding binding) =>
        HostEndpoints.Facade<IObjectStorageAccess>(binding).Storage;

    private static async Task<T> GuardedAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (ObjectStorageMigrationInProgressException exception)
        {
            throw new PoolCallException(StorageFaultCodes.MigrationInProgress, exception.Message);
        }
        catch (ObjectStorageUnavailableException exception)
        {
            throw new PoolCallException(StorageFaultCodes.Unavailable, exception.Message);
        }
    }

    private static Task<StorageFlagResponse> ExistsAsync(PooledBinding binding, StorageKeyRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () => new StorageFlagResponse(await StorageOf(binding).ExistsAsync(request.Key, cancellationToken).ConfigureAwait(false)));

    private static Task<StorageMetadataResponse> MetadataAsync(PooledBinding binding, StorageKeyRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            var metadata = await StorageOf(binding).GetMetadataAsync(request.Key, cancellationToken).ConfigureAwait(false);
            return new StorageMetadataResponse(metadata is null ? null : new StorageMetadataWire(metadata.Key, metadata.SizeBytes, metadata.CreatedUtc, metadata.UpdatedUtc));
        });

    private static Task<StorageFlagResponse> DeleteAsync(PooledBinding binding, StorageKeyRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () => new StorageFlagResponse(await StorageOf(binding).DeleteAsync(request.Key, cancellationToken).ConfigureAwait(false)));

    private static Task<StorageLimitsResponse> LimitsAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken) =>
        GuardedAsync(() => Task.FromResult(new StorageLimitsResponse(StorageOf(binding).Limits.MaxObjectSizeBytes)));

    private static Task<PoolEmpty> PutAsync(PooledBinding binding, StoragePutRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            RequireChunkSize(request.Data);
            await StorageOf(binding).PutBytesAsync(request.Key, request.Data, new PutOptions(request.Sensitive), cancellationToken).ConfigureAwait(false);
            return new PoolEmpty();
        });

    private Task<StorageWriteOpenResponse> WriteOpenAsync(PooledBinding binding, StorageWriteOpenRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(() =>
        {
            var storage = StorageOf(binding);
            if (request.SizeHint > storage.Limits.MaxObjectSizeBytes)
            {
                throw new PoolCallException(HostFaultCodes.ArgumentInvalid, $"The object of {request.SizeHint} bytes exceeds the maximum of {storage.Limits.MaxObjectSizeBytes} bytes.");
            }

            var upload = PooledUpload.Create(storage, request.Key, request.SizeHint, new PutOptions(request.Sensitive));
            var handleId = handles.Open(
                binding,
                upload,
                closeWhenIdle: true,
                new PooledHandleCap(PooledHandleLimits.MaxUploadsPerInstance, HandleCodes.Limit, "The instance has too many uploads open."),
                new PooledHandleCap(PooledHandleLimits.MaxUploadsPerReplica, HandleCodes.Limit, "The pool replica has too many uploads open."),
                PooledHandleLimits.UploadLifetime);
            upload.Start();
            return Task.FromResult(new StorageWriteOpenResponse(handleId));
        });

    private Task<PoolEmpty> WriteChunkAsync(PooledBinding binding, StorageWriteChunkRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            RequireChunkSize(request.Data);
            return await StepAsync<PooledUpload, PoolEmpty>(
                binding,
                request.HandleId,
                async upload =>
                {
                    await upload.WriteAsync(request.Data, cancellationToken).ConfigureAwait(false);
                    return (new PoolEmpty(), false);
                }).ConfigureAwait(false);
        });

    private Task<PoolEmpty> WriteCommitAsync(PooledBinding binding, StorageHandleRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(() =>
            StepAsync<PooledUpload, PoolEmpty>(
                binding,
                request.HandleId,
                async upload =>
                {
                    await upload.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return (new PoolEmpty(), true);
                }));

    private static void RequireChunkSize(byte[] data)
    {
        if (data.Length > StorageWireLimits.ChunkBytes)
        {
            throw new PoolCallException(HostFaultCodes.ArgumentInvalid, $"A chunk holds at most {StorageWireLimits.ChunkBytes} bytes.");
        }
    }

    private Task<StorageReadOpenResponse> ReadOpenAsync(PooledBinding binding, StorageKeyRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            var stream = await StorageOf(binding).OpenReadAsync(request.Key, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return new StorageReadOpenResponse(false, null, null, [], true);
            }

            long? length;
            byte[] data;
            bool ended;
            try
            {
                length = stream.CanSeek ? stream.Length : null;
                (data, ended) = await ReadChunkAsync(stream, cancellationToken).ConfigureAwait(false);
                if (ended)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    return new StorageReadOpenResponse(true, null, length, data, true);
                }
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var handleId = handles.Open(binding, new ReadHandle(stream), closeWhenIdle: true);
            return new StorageReadOpenResponse(true, handleId, length, data, false);
        });

    private Task<StorageChunkResponse> ReadNextAsync(PooledBinding binding, StorageHandleRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            var (data, ended) = await StepAsync<ReadHandle, (byte[] Data, bool Ended)>(
                binding,
                request.HandleId,
                async read =>
                {
                    var chunk = await ReadChunkAsync(read.Stream, cancellationToken).ConfigureAwait(false);
                    return (chunk, chunk.Ended);
                }).ConfigureAwait(false);
            return new StorageChunkResponse(data, ended);
        });

    private Task<StorageListResponse> ListOpenAsync(PooledBinding binding, StorageListOpenRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            var storage = StorageOf(binding);
            ListHandle? list = null;
            IReadOnlyList<string> keys;
            try
            {
                list = new ListHandle(token => storage.ListKeysAsync(request.KeyPrefix, token));
                bool ended;
                (keys, ended) = await list.NextPageAsync(cancellationToken).ConfigureAwait(false);
                if (ended)
                {
                    await list.DisposeAsync().ConfigureAwait(false);
                    return new StorageListResponse(null, keys, true);
                }
            }
            catch
            {
                if (list is not null)
                {
                    await list.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }

            var handleId = handles.Open(binding, list, closeWhenIdle: true);
            return new StorageListResponse(handleId, keys, false);
        });

    private Task<StorageListResponse> ListNextAsync(PooledBinding binding, StorageHandleRequest request, CancellationToken cancellationToken) =>
        GuardedAsync(async () =>
        {
            var (keys, ended) = await StepAsync<ListHandle, (IReadOnlyList<string> Keys, bool Ended)>(
                binding,
                request.HandleId,
                async list =>
                {
                    var page = await list.NextPageAsync(cancellationToken).ConfigureAwait(false);
                    return (page, page.Ended);
                }).ConfigureAwait(false);
            return new StorageListResponse(ended ? null : request.HandleId, keys, ended);
        });

    private async Task<TResult> StepAsync<TResource, TResult>(
        PooledBinding binding,
        Guid handleId,
        Func<TResource, Task<(TResult Result, bool Ended)>> step)
        where TResource : class
    {
        var use = handles.Use<TResource>(binding, handleId);
        TResult result;
        bool ended;
        try
        {
            (result, ended) = await step(use.Resource).ConfigureAwait(false);
        }
        catch
        {
            use.Dispose();
            await handles.CloseAsync(binding, handleId).ConfigureAwait(false);
            throw;
        }

        use.Dispose();
        if (ended)
        {
            await handles.CloseAsync(binding, handleId).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<PoolEmpty> CloseAsync(PooledBinding binding, StorageHandleRequest request, CancellationToken cancellationToken)
    {
        await handles.CloseAsync(binding, request.HandleId).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<(byte[] Data, bool Ended)> ReadChunkAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StorageWireLimits.ChunkBytes);
        try
        {
            var filled = 0;
            var ended = false;
            while (filled < StorageWireLimits.ChunkBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(filled, StorageWireLimits.ChunkBytes - filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    ended = true;
                    break;
                }

                filled += read;
            }

            return (buffer.AsSpan(0, filled).ToArray(), ended);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class ReadHandle(Stream stream) : IAsyncDisposable
    {
        public Stream Stream { get; } = stream;

        public ValueTask DisposeAsync() => Stream.DisposeAsync();
    }

    private sealed class ListHandle : IAsyncDisposable
    {
        private readonly CancellationTokenSource source = new();
        private readonly IAsyncEnumerator<string> enumerator;

        public ListHandle(Func<CancellationToken, IAsyncEnumerable<string>> keys)
        {
            try
            {
                enumerator = keys(source.Token).GetAsyncEnumerator(source.Token);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        public async Task<(IReadOnlyList<string> Keys, bool Ended)> NextPageAsync(CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), source);
            cancellationToken.ThrowIfCancellationRequested();
            var keys = new List<string>();
            var ended = false;
            while (keys.Count < StorageWireLimits.ListPageKeys)
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    ended = true;
                    break;
                }

                keys.Add(enumerator.Current);
            }

            source.Token.ThrowIfCancellationRequested();
            return (keys, ended);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                source.Dispose();
            }
        }
    }
}
