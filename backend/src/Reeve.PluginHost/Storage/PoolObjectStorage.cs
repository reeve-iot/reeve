using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Storage;

internal sealed class PoolObjectStorage(Guid instanceId, HostCalls calls, TimeProvider timeProvider) : IObjectStorage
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
        var open = await ReadOpenAsync(key, ct).ConfigureAwait(false);
        if (!open.Found)
        {
            return null;
        }

        if (open.End)
        {
            return open.Data;
        }

        var handleId = open.HandleId!.Value;
        if (open.Length > Array.MaxLength)
        {
            CloseInBackground(handleId);
            throw TooLong();
        }

        var capacity = (int)Math.Min(Math.Max(open.Length ?? 0, open.Data.Length), Array.MaxLength);
        var buffer = new byte[capacity];
        open.Data.CopyTo(buffer, 0);
        var count = open.Data.Length;
        while (true)
        {
            var chunk = await ReadNextAsync(handleId, ct).ConfigureAwait(false);
            if ((long)count + chunk.Data.Length > Array.MaxLength)
            {
                CloseInBackground(handleId);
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
        var open = await ReadOpenAsync(key, ct).ConfigureAwait(false);
        return open.Found ? new PoolRemoteReadStream(this, open.End ? null : open.HandleId, open.Length, open.Data) : null;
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
            async (handleId, token) =>
            {
                for (var offset = 0; offset < data.Length; offset += StorageWireLimits.ChunkBytes)
                {
                    var slice = data.Slice(offset, Math.Min(StorageWireLimits.ChunkBytes, data.Length - offset));
                    await WriteChunkAsync(handleId, slice.ToArray(), token).ConfigureAwait(false);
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
            async (handleId, token) =>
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
                            await WriteChunkAsync(handleId, buffer.AsSpan(0, filled).ToArray(), token).ConfigureAwait(false);
                            filled = 0;
                            lastSent = timeProvider.GetTimestamp();
                        }
                    }

                    if (filled > 0)
                    {
                        await WriteChunkAsync(handleId, buffer.AsSpan(0, filled).ToArray(), token).ConfigureAwait(false);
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
        var page = await SendAsync(StorageTargets.ListOpen, new StorageListOpenRequest(instanceId, keyPrefix), Json.StorageListOpenRequest, Json.StorageListResponse, ct).ConfigureAwait(false);
        var handleId = page.End ? null : page.HandleId;
        try
        {
            while (true)
            {
                foreach (var key in page.Keys)
                {
                    yield return key;
                }

                if (handleId is not { } open)
                {
                    yield break;
                }

                handleId = null;
                page = await StepAsync(open, StorageTargets.ListNext, new StorageHandleRequest(instanceId, open), Json.StorageHandleRequest, Json.StorageListResponse, ct).ConfigureAwait(false);
                handleId = page.End ? null : open;
            }
        }
        finally
        {
            if (handleId is { } left)
            {
                CloseInBackground(left);
            }
        }
    }

    internal Task<StorageChunkResponse> ReadNextAsync(Guid handleId, CancellationToken cancellationToken) =>
        StepAsync(handleId, StorageTargets.ReadNext, new StorageHandleRequest(instanceId, handleId), Json.StorageHandleRequest, Json.StorageChunkResponse, cancellationToken);

    internal void CloseInBackground(Guid handleId) => _ = CloseAsync(handleId);

    private Task<StorageReadOpenResponse> ReadOpenAsync(string key, CancellationToken cancellationToken) =>
        SendAsync(StorageTargets.ReadOpen, new StorageKeyRequest(instanceId, key), Json.StorageKeyRequest, Json.StorageReadOpenResponse, cancellationToken, ReadOpenDeadline);

    private Task WriteChunkAsync(Guid handleId, byte[] data, CancellationToken cancellationToken) =>
        SendAsync(StorageTargets.WriteChunk, new StorageWriteChunkRequest(instanceId, handleId, data), Json.StorageWriteChunkRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken);

    private async Task UploadAsync(string key, long? sizeHint, bool sensitive, Func<Guid, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        var open = await SendAsync(StorageTargets.WriteOpen, new StorageWriteOpenRequest(instanceId, key, sizeHint, sensitive), Json.StorageWriteOpenRequest, Json.StorageWriteOpenResponse, cancellationToken).ConfigureAwait(false);
        try
        {
            await send(open.HandleId, cancellationToken).ConfigureAwait(false);
            await SendAsync(StorageTargets.WriteCommit, new StorageHandleRequest(instanceId, open.HandleId), Json.StorageHandleRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken, CommitDeadline).ConfigureAwait(false);
        }
        catch
        {
            CloseInBackground(open.HandleId);
            throw;
        }
    }

    private static IOException TooLong() => new("The object is too long to be read into one array.");

    private async Task<TResponse> StepAsync<TRequest, TResponse>(
        Guid handleId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            return await calls.CallAsync(target, request, requestInfo, responseInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (HostCallFailedException exception) when (exception.Code is HandleCodes.Unknown or HandleCodes.Busy)
        {
            throw PoolStorageFaults.ToPluginException(exception);
        }
        catch (Exception exception)
        {
            CloseInBackground(handleId);
            if (PoolStorageFaults.IsHostFailure(exception))
            {
                throw PoolStorageFaults.ToPluginException(exception);
            }

            throw;
        }
    }

    private async Task CloseAsync(Guid handleId)
    {
        try
        {
            await calls.CallAsync(StorageTargets.Close, new StorageHandleRequest(instanceId, handleId), Json.StorageHandleRequest, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }
    }

    private async Task SendAsync<TRequest>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<PoolEmpty> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null) =>
        await SendAsync<TRequest, PoolEmpty>(target, request, requestInfo, responseInfo, cancellationToken, deadline).ConfigureAwait(false);

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null)
    {
        try
        {
            return await calls.CallAsync(target, request, requestInfo, responseInfo, cancellationToken, deadline).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolStorageFaults.IsHostFailure(exception))
        {
            throw PoolStorageFaults.ToPluginException(exception);
        }
    }
}
