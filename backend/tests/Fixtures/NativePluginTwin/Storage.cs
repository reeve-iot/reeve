using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private const int ChunkBytes = 262_144;
    private const int UploadBytes = 600_000;

    private Task<string>? StorageAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "settings.config.get" => SettingsAsync(async store => new SettingsConfigGetResponse(await store.GetInstanceConfigAsync(NativeJson.Read<InstanceIdRequest>(request).InstanceId, cancellationToken)), cancellationToken),
        "settings.config.save" => SettingsAsync(store => SaveConfigAsync(store, NativeJson.Read<SettingsConfigSaveRequest>(request), cancellationToken), cancellationToken),
        "settings.config.delete" => SettingsAsync(store => store.DeleteInstanceConfigAsync(NativeJson.Read<InstanceIdRequest>(request).InstanceId, cancellationToken), cancellationToken),
        "settings.value.get" => SettingsAsync(store => ReadValueAsync(store, NativeJson.Read<SettingsValueGetRequest>(request), cancellationToken), cancellationToken),
        "settings.value.save" => SettingsAsync(store => SaveValueAsync(store, NativeJson.Read<SettingsValueSaveRequest>(request), cancellationToken), cancellationToken),
        "cache.get" => AnswerAsync(CachedAsync(cache => cache.GetAsync(KeyOf(request), cancellationToken))),
        "cache.get_delete" => AnswerAsync(CachedAsync(cache => cache.GetDeleteAsync(KeyOf(request), cancellationToken))),
        "cache.set" => AnswerAsync(CacheSetAsync(NativeJson.Read<CacheSetRequest>(request), cancellationToken)),
        "cache.try_set" => AnswerAsync(CacheTrySetAsync(NativeJson.Read<CacheSetRequest>(request), cancellationToken)),
        "cache.remove" => AnswerAsync(CacheRemoveAsync(KeyOf(request), cancellationToken)),
        "data.protect" => AnswerAsync(Task.FromResult(new DataResponse(host.DataProtector.Protect(NativeJson.Read<DataRequest>(request).Data)))),
        "data.unprotect" => AnswerAsync(Task.FromResult(new DataResponse(host.DataProtector.Unprotect(NativeJson.Read<DataRequest>(request).Data)))),
        _ => ObjectAsync(operation, request, cancellationToken),
    };

    private Task<string>? ObjectAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "storage.exists" => AnswerAsync(ExistsAsync(KeyOf(request), cancellationToken)),
        "storage.metadata" => AnswerAsync(MetadataAsync(KeyOf(request), cancellationToken)),
        "storage.delete" => AnswerAsync(DeleteAsync(KeyOf(request), cancellationToken)),
        "storage.limits" => AnswerAsync(LimitsAsync()),
        "storage.put" => AnswerAsync(PutAsync(NativeJson.Read<StoragePutRequest>(request), cancellationToken)),
        "storage/read" => ReadAllAsync(cancellationToken),
        "storage/read-first" => ReadFirstAsync(cancellationToken),
        "storage/write" => WriteAllAsync(new MemoryStream(new byte[UploadBytes]), cancellationToken),
        "storage/write-given-up" => GiveUpWritingAsync(cancellationToken),
        "storage/list" => ListAsync(int.MaxValue, cancellationToken),
        "storage/list-first" => ListAsync(1, cancellationToken),
        _ => null,
    };

    private IObjectStorage Objects() => Service<IObjectStorageAccess>(NativeServices.Storage).Storage;

    private static string KeyOf(string request) => NativeJson.Read<KeyRequest>(request).Key;

    private async Task<string> SettingsAsync<T>(Func<IIntegrationSettingsStore, Task<T>> work, CancellationToken cancellationToken) =>
        await AnswerAsync(Service<ISettingsStoreAccess>(NativeServices.Settings).WithSettingsStoreAsync((store, _) => work(store), cancellationToken));

    private async Task<string> SettingsAsync(Func<IIntegrationSettingsStore, Task> work, CancellationToken cancellationToken) =>
        await AnswerAsync(Service<ISettingsStoreAccess>(NativeServices.Settings).WithSettingsStoreAsync((store, _) => work(store), cancellationToken));

    private static Task SaveConfigAsync(IIntegrationSettingsStore store, SettingsConfigSaveRequest request, CancellationToken cancellationToken) =>
        store.SaveInstanceConfigAsync(request.InstanceId, request.Config, request.SensitiveFieldNames, request.UpdatedAtUtc ?? DateTimeOffset.UtcNow, cancellationToken);

    private static async Task<SettingsValueGetResponse> ReadValueAsync(IIntegrationSettingsStore store, SettingsValueGetRequest request, CancellationToken cancellationToken) =>
        new(await store.GetValueAsync<JsonElement?>(request.IntegrationKey, request.SettingKey, cancellationToken));

    private static Task SaveValueAsync(IIntegrationSettingsStore store, SettingsValueSaveRequest request, CancellationToken cancellationToken) =>
        store.SaveValueAsync(request.IntegrationKey, request.SettingKey, request.Value, request.UpdatedAtUtc ?? DateTimeOffset.UtcNow, cancellationToken);

    private IPluginDistributedCache Cache() => Service<IPluginDistributedCache>(NativeServices.Cache);

    private async Task<CacheValueResponse> CachedAsync(Func<IPluginDistributedCache, Task<string?>> read) => new(await read(Cache()));

    private async Task CacheSetAsync(CacheSetRequest request, CancellationToken cancellationToken) =>
        await Cache().SetAsync(request.Key, request.Value, Ttl(request), cancellationToken);

    private async Task<CacheTrySetResponse> CacheTrySetAsync(CacheSetRequest request, CancellationToken cancellationToken) =>
        new(await Cache().TrySetAsync(request.Key, request.Value, Ttl(request), cancellationToken));

    private async Task CacheRemoveAsync(string key, CancellationToken cancellationToken) => await Cache().RemoveAsync(key, cancellationToken);

    private static TimeSpan? Ttl(CacheSetRequest request) => request.TtlMs is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null;

    private async Task<StorageExistsResponse> ExistsAsync(string key, CancellationToken cancellationToken) => new(await Objects().ExistsAsync(key, cancellationToken));

    private async Task<StorageMetadataResponse> MetadataAsync(string key, CancellationToken cancellationToken) => new(await Objects().GetMetadataAsync(key, cancellationToken));

    private async Task<StorageDeleteResponse> DeleteAsync(string key, CancellationToken cancellationToken) => new(await Objects().DeleteAsync(key, cancellationToken));

    private async Task<StorageLimitsResponse> LimitsAsync()
    {
        await Task.Yield();
        return new StorageLimitsResponse(Objects().Limits.MaxObjectSizeBytes, ChunkBytes);
    }

    private async Task PutAsync(StoragePutRequest request, CancellationToken cancellationToken) =>
        await Objects().PutBytesAsync(request.Key, request.Data, new PutOptions(request.Sensitive), cancellationToken);

    private async Task<string> ReadAllAsync(CancellationToken cancellationToken)
    {
        await using var stream = await Objects().OpenReadAsync("log", cancellationToken);
        if (stream is null)
        {
            return "nothing";
        }

        using var all = new MemoryStream();
        await stream.CopyToAsync(all, cancellationToken);
        return Convert.ToBase64String(all.ToArray());
    }

    private async Task<string> ReadFirstAsync(CancellationToken cancellationToken)
    {
        await using var stream = await Objects().OpenReadAsync("log", cancellationToken);
        var part = new byte[3];
        await stream!.ReadExactlyAsync(part, cancellationToken);
        return Convert.ToBase64String(part);
    }

    private async Task<string> WriteAllAsync(Stream source, CancellationToken cancellationToken)
    {
        await Objects().PutStreamAsync("log", source, UploadBytes, new PutOptions(Sensitive: true), cancellationToken);
        return "written";
    }

    private async Task<string> GiveUpWritingAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await WriteAllAsync(new BrokenStream(), cancellationToken);
        }
        catch (BrokenStreamException)
        {
            return "given up";
        }
    }

    private async Task<string> ListAsync(int most, CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        await foreach (var key in Objects().ListKeysAsync("logs/", cancellationToken))
        {
            keys.Add(key);
            if (keys.Count == most)
            {
                break;
            }
        }

        return string.Join(' ', keys);
    }

    private sealed class BrokenStreamException : Exception;

    private sealed class BrokenStream : MemoryStream
    {
        private bool read;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (read)
            {
                throw new BrokenStreamException();
            }

            read = true;
            buffer.Span.Clear();
            return ValueTask.FromResult(buffer.Length);
        }
    }
}
