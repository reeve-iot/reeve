using System.Collections.Concurrent;
using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Storage;
using Reeve.PluginNative;
using StorageWireLimits = Reeve.PluginHost.Protocol.Plugins.StorageWireLimits;

namespace Reeve.PluginHost.Native;

internal sealed class StorageOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        RegisterSettings(operations);
        RegisterCache(operations);
        RegisterObjects(operations);
        RegisterTransfers(operations);
        operations.Handle(NativeOperations.DataProtect, (host, request, _) => Task.Run(() => new DataResponse(host.Services.DataProtector.Protect(request.Data))));
        operations.Handle(NativeOperations.DataUnprotect, (host, request, _) => Task.Run(() => new DataResponse(host.Services.DataProtector.Unprotect(request.Data))));
    }

    private static void RegisterSettings(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.SettingsConfigGet, (host, request, token) =>
            Settings(host).WithSettingsStoreAsync(async (store, ct) => new SettingsConfigGetResponse(await store.GetInstanceConfigAsync(request.InstanceId, ct).ConfigureAwait(false)), token));
        operations.Handle(NativeOperations.SettingsConfigSave, (host, request, token) =>
            Settings(host).WithSettingsStoreAsync((store, ct) => store.SaveInstanceConfigAsync(request.InstanceId, request.Config, request.SensitiveFieldNames, request.UpdatedAtUtc ?? DateTimeOffset.UtcNow, ct), token));
        operations.Handle(NativeOperations.SettingsConfigDelete, (host, request, token) =>
            Settings(host).WithSettingsStoreAsync((store, ct) => store.DeleteInstanceConfigAsync(request.InstanceId, ct), token));
        operations.Handle(NativeOperations.SettingsValueGet, (host, request, token) =>
            Settings(host).WithSettingsStoreAsync(async (store, ct) => new SettingsValueGetResponse(await store.GetValueAsync(request.IntegrationKey, request.SettingKey, NativeJson.Info<JsonElement?>(), ct).ConfigureAwait(false)), token));
        operations.Handle(NativeOperations.SettingsValueSave, (host, request, token) =>
            Settings(host).WithSettingsStoreAsync((store, ct) => store.SaveValueAsync(request.IntegrationKey, request.SettingKey, request.Value, NativeJson.Info<JsonElement>(), request.UpdatedAtUtc ?? DateTimeOffset.UtcNow, ct), token));
    }

    private static void RegisterCache(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.CacheGet, async (host, request, token) => new CacheValueResponse(await Cache(host).GetAsync(request.Key, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.CacheGetDelete, async (host, request, token) => new CacheValueResponse(await Cache(host).GetDeleteAsync(request.Key, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.CacheSet, (host, request, token) => Cache(host).SetAsync(request.Key, request.Value, Ttl(request), token));
        operations.Handle(NativeOperations.CacheTrySet, async (host, request, token) => new CacheTrySetResponse(await Cache(host).TrySetAsync(request.Key, request.Value, Ttl(request), token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.CacheRemove, (host, request, token) => Cache(host).RemoveAsync(request.Key, token));
    }

    private static void RegisterObjects(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.StorageExists, async (host, request, token) => new StorageExistsResponse(await Storage(host).ExistsAsync(request.Key, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.StorageMetadata, async (host, request, token) => new StorageMetadataResponse(await Storage(host).GetMetadataAsync(request.Key, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.StorageDelete, async (host, request, token) => new StorageDeleteResponse(await Storage(host).DeleteAsync(request.Key, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.StorageLimits, (host, _, _) => Task.Run(() => new StorageLimitsResponse(Storage(host).Limits.MaxObjectSizeBytes, StorageWireLimits.ChunkBytes)));
        operations.Handle(NativeOperations.StoragePut, (host, request, token) => Storage(host).PutBytesAsync(request.Key, request.Data, new PutOptions(request.Sensitive), token));
    }

    private static void RegisterTransfers(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.StorageReadOpen, async (host, request, token) =>
        {
            var (storage, handles) = (Storage(host), Handles(host));
            var (open, handle) = await storage.ReadOpenAsync(request.Key, token).ConfigureAwait(false);
            return new StorageReadOpenResponse(open.Found, open.Data, handle is null, handles.Keep(storage, handle), open.Length);
        });
        operations.Handle(NativeOperations.StorageReadNext, async (host, request, token) =>
        {
            var chunk = await Handles(host).UseAsync(request.HandleId, (storage, handle) => storage.ReadNextAsync(handle, token)).ConfigureAwait(false);
            Forget(host, request.HandleId, chunk.End);
            return new StorageChunkResponse(chunk.Data, chunk.End);
        });
        operations.Handle(NativeOperations.StorageListOpen, async (host, request, token) =>
        {
            var (storage, handles) = (Storage(host), Handles(host));
            var (page, handle) = await storage.ListOpenAsync(request.KeyPrefix, token).ConfigureAwait(false);
            return new StorageListResponse(page.Keys, page.End, handles.Keep(storage, handle));
        });
        operations.Handle(NativeOperations.StorageListNext, async (host, request, token) =>
        {
            var page = await Handles(host).UseAsync(request.HandleId, (storage, handle) => storage.ListNextAsync(handle, token)).ConfigureAwait(false);
            Forget(host, request.HandleId, page.End);
            return new StorageListResponse(page.Keys, page.End, page.End ? null : request.HandleId);
        });
        operations.Handle(NativeOperations.StorageWriteOpen, async (host, request, token) =>
        {
            var (storage, handles) = (Storage(host), Handles(host));
            var handle = await storage.WriteOpenAsync(request.Key, request.SizeHint, request.Sensitive, token).ConfigureAwait(false);
            handles.Keep(storage, handle);
            return new StorageWriteOpenResponse(handle.Id);
        });
        operations.Handle(NativeOperations.StorageWriteChunk, (host, request, token) =>
            Handles(host).UseAsync(request.HandleId, (storage, handle) => UploadAsync(storage, handle, () => storage.WriteChunkAsync(handle, request.Data, token))));
        operations.Handle(NativeOperations.StorageWriteCommit, async (host, request, token) =>
        {
            await Handles(host).UseAsync(request.HandleId, (storage, handle) => UploadAsync(storage, handle, () => storage.CommitAsync(handle, token))).ConfigureAwait(false);
            Forget(host, request.HandleId, ended: true);
        });
        operations.Handle(NativeOperations.StorageClose, (host, request, _) =>
            Handles(host).Take(request.HandleId) is { } left ? left.Storage.CloseAsync(left.Handle) : Task.CompletedTask);
    }

    private static async Task<Empty> UploadAsync(PoolObjectStorage storage, StorageHandle handle, Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
            return Empty.Value;
        }
        catch (Exception exception) when (exception is not StorageHandleBusyException)
        {
            storage.CloseInBackground(handle);
            throw;
        }
    }

    private static void Forget(NativeHost host, Guid handleId, bool ended)
    {
        if (ended)
        {
            Handles(host).Take(handleId);
        }
    }

    private static ISettingsStoreAccess Settings(NativeHost host) => host.Service<ISettingsStoreAccess>(NativeServices.Settings);

    private static IPluginDistributedCache Cache(NativeHost host) => host.Service<IPluginDistributedCache>(NativeServices.Cache);

    private static TimeSpan? Ttl(CacheSetRequest request) => request.TtlMs is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null;

    private static PoolObjectStorage Storage(NativeHost host) => (PoolObjectStorage)host.Service<IObjectStorageAccess>(NativeServices.Storage).Storage;

    private static StorageHandles Handles(NativeHost host) => host.State.Of<StorageHandles>();
}

internal sealed class StorageHandles : IDisposable
{
    private readonly ConcurrentDictionary<Guid, (PoolObjectStorage Storage, StorageHandle Handle)> open = new();
    private volatile bool disposed;

    public Guid? Keep(PoolObjectStorage storage, StorageHandle? opened)
    {
        if (opened is not { } handle)
        {
            return null;
        }

        open[handle.Id] = (storage, handle);
        if (disposed)
        {
            Dispose();
        }

        return handle.Id;
    }

    public async Task<T> UseAsync<T>(Guid id, Func<PoolObjectStorage, StorageHandle, Task<T>> use)
    {
        if (!open.TryGetValue(id, out var found))
        {
            throw new StorageStreamClosedException();
        }

        try
        {
            return await use(found.Storage, found.Handle).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not StorageHandleBusyException)
        {
            Take(id);
            throw;
        }
    }

    public (PoolObjectStorage Storage, StorageHandle Handle)? Take(Guid id) =>
        open.TryRemove(id, out var taken) ? taken : null;

    public void Dispose()
    {
        disposed = true;
        foreach (var id in open.Keys)
        {
            if (Take(id) is { } left)
            {
                left.Storage.CloseInBackground(left.Handle);
            }
        }
    }
}
