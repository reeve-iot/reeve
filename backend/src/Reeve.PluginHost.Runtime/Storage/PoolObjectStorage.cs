using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Storage;

internal sealed class PoolObjectStorage(Guid instanceId, HostCalls calls, TimeProvider timeProvider, IReplicaView? replicas = null) : IObjectStorage
{
    public static readonly TimeSpan CommitDeadline = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan ReadOpenDeadline = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);

    private static readonly PoolStorageJson Json = PoolStorageJson.Default;

    public ObjectStorageLimits Limits
    {
        get
        {
            try
            {
                var response = calls.Blocking(StorageTargets.Limits, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, Json.StorageLimitsResponse);
                return new ObjectStorageLimits(response.MaxObjectSizeBytes);
            }
            catch (Exception exception) when (PoolStorageFaults.IsHostFailure(exception))
            {
                throw PoolStorageFaults.ToPluginException(exception);
            }
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return (await SendAsync(StorageTargets.Exists, new StorageKeyRequest(instanceId, key), Json.StorageKeyRequest, Json.StorageFlagResponse, ct).ConfigureAwait(false)).Value;
    }

    public async Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var response = await SendAsync(StorageTargets.Metadata, new StorageKeyRequest(instanceId, key), Json.StorageKeyRequest, Json.StorageMetadataResponse, ct).ConfigureAwait(false);
        return response.Metadata is { } wire ? new ObjectMetadata(wire.Key, wire.SizeBytes, wire.CreatedUtc, wire.UpdatedUtc) : null;
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return (await SendAsync(StorageTargets.Delete, new StorageKeyRequest(instanceId, key), Json.StorageKeyRequest, Json.StorageFlagResponse, ct).ConfigureAwait(false)).Value;
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var (open, opened) = await ReadOpenAsync(key, ct).ConfigureAwait(false);
        if (!open.Found)
        {
            return null;
        }

        if (opened is not { } handle)
        {
            return open.Data;
        }

        if (open.Length > Array.MaxLength)
        {
            CloseInBackground(handle);
            throw TooLong();
        }

        var capacity = (int)Math.Min(Math.Max(open.Length ?? 0, open.Data.Length), Array.MaxLength);
        var buffer = new byte[capacity];
        open.Data.CopyTo(buffer, 0);
        var count = open.Data.Length;
        while (true)
        {
            var chunk = await ReadNextAsync(handle, ct).ConfigureAwait(false);
            if ((long)count + chunk.Data.Length > Array.MaxLength)
            {
                CloseInBackground(handle);
                throw TooLong();
            }

            if (count + chunk.Data.Length > buffer.Length)
            {
                Array.Resize(ref buffer, (int)Math.Min(Math.Max((long)buffer.Length * 2, count + chunk.Data.Length), Array.MaxLength));
            }

            chunk.Data.CopyTo(buffer, count);
            count += chunk.Data.Length;
            if (chunk.End)
            {
                break;
            }
        }

        if (count != buffer.Length)
        {
            Array.Resize(ref buffer, count);
        }

        return buffer;
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var (open, handle) = await ReadOpenAsync(key, ct).ConfigureAwait(false);
        return open.Found ? new PoolRemoteReadStream(this, handle, open.Length, open.Data) : null;
    }

    public async Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var sensitive = options?.Sensitive ?? false;
        if (data.Length <= StorageWireLimits.ChunkBytes)
        {
            await SendAsync(StorageTargets.Put, new StoragePutRequest(instanceId, key, data.ToArray(), sensitive), Json.StoragePutRequest, PoolProtocolJson.Default.PoolEmpty, ct).ConfigureAwait(false);
            return;
        }

        await UploadAsync(
            key,
            data.Length,
            sensitive,
            async (handle, token) =>
            {
                for (var offset = 0; offset < data.Length; offset += StorageWireLimits.ChunkBytes)
                {
                    var slice = data.Slice(offset, Math.Min(StorageWireLimits.ChunkBytes, data.Length - offset));
                    await WriteChunkAsync(handle, slice.ToArray(), token).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);
    }

    public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(source);
        return UploadAsync(
            key,
            sizeHint,
            options?.Sensitive ?? false,
            async (handle, token) =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(StorageWireLimits.ChunkBytes);
                try
                {
                    var filled = 0;
                    var lastSent = timeProvider.GetTimestamp();
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(filled, StorageWireLimits.ChunkBytes - filled), token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        filled += read;
                        if (filled == StorageWireLimits.ChunkBytes || timeProvider.GetElapsedTime(lastSent) >= FlushInterval)
                        {
                            await WriteChunkAsync(handle, buffer.AsSpan(0, filled).ToArray(), token).ConfigureAwait(false);
                            filled = 0;
                            lastSent = timeProvider.GetTimestamp();
                        }
                    }

                    if (filled > 0)
                    {
                        await WriteChunkAsync(handle, buffer.AsSpan(0, filled).ToArray(), token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            },
            ct);
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (page, handle) = await ListOpenAsync(keyPrefix, ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                foreach (var key in page.Keys)
                {
                    yield return key;
                }

                if (handle is not { } open)
                {
                    yield break;
                }

                handle = null;
                page = await ListNextAsync(open, ct).ConfigureAwait(false);
                handle = page.End ? null : open;
            }
        }
        finally
        {
            if (handle is { } left)
            {
                CloseInBackground(left);
            }
        }
    }

    internal async Task<(StorageReadOpenResponse Open, StorageHandle? Handle)> ReadOpenAsync(string key, CancellationToken cancellationToken)
    {
        var route = TransferRoute();
        var open = await SendAsync(StorageTargets.ReadOpen, new StorageKeyRequest(instanceId, key), Json.StorageKeyRequest, Json.StorageReadOpenResponse, cancellationToken, ReadOpenDeadline, route).ConfigureAwait(false);
        return (open, open is { Found: true, End: false } ? new StorageHandle(open.HandleId!.Value, route) : null);
    }

    internal Task<StorageChunkResponse> ReadNextAsync(StorageHandle handle, CancellationToken cancellationToken) =>
        StepAsync(handle, StorageTargets.ReadNext, new StorageHandleRequest(instanceId, handle.Id), Json.StorageHandleRequest, Json.StorageChunkResponse, cancellationToken);

    internal async Task<(StorageListResponse Page, StorageHandle? Handle)> ListOpenAsync(string? keyPrefix, CancellationToken cancellationToken)
    {
        var route = TransferRoute();
        var page = await SendAsync(StorageTargets.ListOpen, new StorageListOpenRequest(instanceId, keyPrefix), Json.StorageListOpenRequest, Json.StorageListResponse, cancellationToken, route: route).ConfigureAwait(false);
        return (page, page.End ? null : new StorageHandle(page.HandleId!.Value, route));
    }

    internal Task<StorageListResponse> ListNextAsync(StorageHandle handle, CancellationToken cancellationToken) =>
        StepAsync(handle, StorageTargets.ListNext, new StorageHandleRequest(instanceId, handle.Id), Json.StorageHandleRequest, Json.StorageListResponse, cancellationToken);

    internal async Task<StorageHandle> WriteOpenAsync(string key, long? sizeHint, bool sensitive, CancellationToken cancellationToken)
    {
        var route = TransferRoute();
        var open = await SendAsync(StorageTargets.WriteOpen, new StorageWriteOpenRequest(instanceId, key, sizeHint, sensitive), Json.StorageWriteOpenRequest, Json.StorageWriteOpenResponse, cancellationToken, route: route).ConfigureAwait(false);
        return new StorageHandle(open.HandleId, route);
    }

    internal void CloseInBackground(StorageHandle handle) => _ = CloseAsync(handle);

    private PoolRoute? TransferRoute()
    {
        if (replicas is null)
        {
            return null;
        }

        if (replicas.For(instanceId) is not { } replica)
        {
            var unreachable = new PoolCallException(PoolCallCodes.SessionEnded, "No backend replica that can take the storage transfer is reachable.");
            throw new ObjectStorageUnavailableException(unreachable.Message, unreachable);
        }

        return new PoolRoute.Replica(replica.ReplicaId);
    }

    internal async Task WriteChunkAsync(StorageHandle handle, byte[] data, CancellationToken cancellationToken)
    {
        try
        {
            await calls.CallAsync(StorageTargets.WriteChunk, new StorageWriteChunkRequest(instanceId, handle.Id, data), Json.StorageWriteChunkRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken, route: handle.Route).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolStorageFaults.OfTransfer(exception) is { } fault)
        {
            throw fault;
        }
    }

    internal async Task CommitAsync(StorageHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            await calls.CallAsync(StorageTargets.WriteCommit, new StorageHandleRequest(instanceId, handle.Id), Json.StorageHandleRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken, CommitDeadline, route: handle.Route).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new IOException(PoolStorageFaults.UnconfirmedCommitMessage, exception);
        }
        catch (Exception exception) when (PoolStorageFaults.OfTransfer(exception) is { } fault)
        {
            throw fault;
        }
    }

    private async Task UploadAsync(string key, long? sizeHint, bool sensitive, Func<StorageHandle, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        var handle = await WriteOpenAsync(key, sizeHint, sensitive, cancellationToken).ConfigureAwait(false);
        try
        {
            await send(handle, cancellationToken).ConfigureAwait(false);
            await CommitAsync(handle, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            CloseInBackground(handle);
            throw;
        }
    }

    private static IOException TooLong() => new("The object is too long to be read into one array.");

    private async Task<TResponse> StepAsync<TRequest, TResponse>(
        StorageHandle handle,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            return await calls.CallAsync(target, request, requestInfo, responseInfo, cancellationToken, route: handle.Route).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var fault = PoolStorageFaults.OfTransfer(exception);
            if (fault is not (StorageStreamClosedException or StorageHandleBusyException))
            {
                CloseInBackground(handle);
            }

            if (fault is not null)
            {
                throw fault;
            }

            throw;
        }
    }

    internal async Task CloseAsync(StorageHandle handle)
    {
        try
        {
            await calls.CallAsync(StorageTargets.Close, new StorageHandleRequest(instanceId, handle.Id), Json.StorageHandleRequest, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None, route: handle.Route).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null,
        PoolRoute? route = null)
    {
        try
        {
            return await calls.CallAsync(target, request, requestInfo, responseInfo, cancellationToken, deadline, route: route).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolStorageFaults.IsHostFailure(exception))
        {
            throw PoolStorageFaults.ToPluginException(exception);
        }
    }
}

internal readonly record struct StorageHandle(Guid Id, PoolRoute? Route);
