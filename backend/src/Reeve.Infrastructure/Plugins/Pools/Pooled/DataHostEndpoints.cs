using Reeve.Contracts.Scenes;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class DataHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(handlers, replicaId, SceneTargets.List, json.InstanceRef, json.SceneListResponse, request => request.InstanceId, ScenesListAsync);
        endpoints.Handle(handlers, replicaId, SceneTargets.Activate, json.ScenesActivateRequest, empty, request => request.InstanceId, ScenesActivateAsync);
        endpoints.Handle(handlers, replicaId, SettingsTargets.ConfigGet, json.SettingsConfigGetRequest, json.SettingsConfigResponse, request => request.InstanceId, ConfigGetAsync);
        endpoints.Handle(handlers, replicaId, SettingsTargets.ConfigSave, json.SettingsConfigSaveRequest, empty, request => request.InstanceId, ConfigSaveAsync);
        endpoints.Handle(handlers, replicaId, SettingsTargets.ConfigDelete, json.SettingsConfigDeleteRequest, empty, request => request.InstanceId, ConfigDeleteAsync);
        endpoints.Handle(handlers, replicaId, SettingsTargets.ValueGet, json.SettingsValueGetRequest, json.SettingsValueResponse, request => request.InstanceId, ValueGetAsync);
        endpoints.Handle(handlers, replicaId, SettingsTargets.ValueSave, json.SettingsValueSaveRequest, empty, request => request.InstanceId, ValueSaveAsync);
        endpoints.Handle(handlers, replicaId, OAuthTargets.TokensGet, json.OAuthTokensGetRequest, json.OAuthTokensResponse, request => request.InstanceId, TokensGetAsync);
        endpoints.Handle(handlers, replicaId, CacheTargets.Get, json.CacheGetRequest, json.CacheValueResponse, request => request.InstanceId, CacheGetAsync);
        endpoints.Handle(handlers, replicaId, CacheTargets.GetDelete, json.CacheGetRequest, json.CacheValueResponse, request => request.InstanceId, CacheGetDeleteAsync);
        endpoints.Handle(handlers, replicaId, CacheTargets.Set, json.CacheSetRequest, empty, request => request.InstanceId, CacheSetAsync);
        endpoints.Handle(handlers, replicaId, CacheTargets.TrySet, json.CacheSetRequest, json.CacheTrySetResponse, request => request.InstanceId, CacheTrySetAsync);
        endpoints.Handle(handlers, replicaId, CacheTargets.Remove, json.CacheRemoveRequest, empty, request => request.InstanceId, CacheRemoveAsync);
        endpoints.Handle(handlers, replicaId, PushTargets.List, json.PushListRequest, json.PushDeviceListResponse, request => request.InstanceId, PushListAsync);
        endpoints.Handle(handlers, replicaId, PushTargets.Delete, json.PushDeleteRequest, empty, request => request.InstanceId, PushDeleteAsync);
    }

    private static async Task<SceneListResponse> ScenesListAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken)
    {
        var scenes = await HostEndpoints.Facade<ISceneControlAccess>(binding)
            .WithSceneServiceAsync<IReadOnlyCollection<SceneSummary>>((service, token) => service.GetScenesAsync(token), cancellationToken)
            .ConfigureAwait(false);
        return new SceneListResponse(PoolContractJson.ToElement(scenes));
    }

    private static async Task<PoolEmpty> ScenesActivateAsync(PooledBinding binding, ScenesActivateRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<ISceneControlAccess>(binding)
            .WithSceneServiceAsync((service, token) => service.ActivateSceneAsync(request.SceneId, token), cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<SettingsConfigResponse> ConfigGetAsync(PooledBinding binding, SettingsConfigGetRequest request, CancellationToken cancellationToken)
    {
        var config = await HostEndpoints.Facade<ISettingsStoreAccess>(binding)
            .WithSettingsStoreAsync<IReadOnlyDictionary<string, string>>((store, token) => store.GetInstanceConfigAsync(request.TargetInstanceId, token), cancellationToken)
            .ConfigureAwait(false);
        return new SettingsConfigResponse(config);
    }

    private static async Task<PoolEmpty> ConfigSaveAsync(PooledBinding binding, SettingsConfigSaveRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<ISettingsStoreAccess>(binding)
            .WithSettingsStoreAsync(
                (store, token) => store.SaveInstanceConfigAsync(request.TargetInstanceId, request.Config, request.SensitiveFieldNames, request.UpdatedAtUtc, token),
                cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<PoolEmpty> ConfigDeleteAsync(PooledBinding binding, SettingsConfigDeleteRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<ISettingsStoreAccess>(binding)
            .WithSettingsStoreAsync((store, token) => store.DeleteInstanceConfigAsync(request.TargetInstanceId, token), cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<SettingsValueResponse> ValueGetAsync(PooledBinding binding, SettingsValueGetRequest request, CancellationToken cancellationToken)
    {
        var value = await HostEndpoints.Facade<ISettingsStoreAccess>(binding)
            .WithSettingsStoreAsync<JsonElement>((store, token) => store.GetValueAsync<JsonElement>(request.IntegrationKey, request.SettingKey, token), cancellationToken)
            .ConfigureAwait(false);
        return new SettingsValueResponse(value.ValueKind is JsonValueKind.Undefined ? null : value.Clone());
    }

    private static async Task<PoolEmpty> ValueSaveAsync(PooledBinding binding, SettingsValueSaveRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<ISettingsStoreAccess>(binding)
            .WithSettingsStoreAsync(
                (store, token) => store.SaveValueAsync(request.IntegrationKey, request.SettingKey, request.Value, request.UpdatedAtUtc, token),
                cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<OAuthTokensResponse> TokensGetAsync(PooledBinding binding, OAuthTokensGetRequest request, CancellationToken cancellationToken)
    {
        var tokens = await HostEndpoints.Facade<IOAuthClientTokenAccess>(binding).GetAsync(request.PluginInstanceId, cancellationToken).ConfigureAwait(false);
        return new OAuthTokensResponse(tokens);
    }

    private static async Task<CacheValueResponse> CacheGetAsync(PooledBinding binding, CacheGetRequest request, CancellationToken cancellationToken)
    {
        var value = await HostEndpoints.Facade<IPluginDistributedCache>(binding).GetAsync(request.Key, cancellationToken).ConfigureAwait(false);
        return new CacheValueResponse(value);
    }

    private static async Task<CacheValueResponse> CacheGetDeleteAsync(PooledBinding binding, CacheGetRequest request, CancellationToken cancellationToken)
    {
        var value = await HostEndpoints.Facade<IPluginDistributedCache>(binding).GetDeleteAsync(request.Key, cancellationToken).ConfigureAwait(false);
        return new CacheValueResponse(value);
    }

    private static async Task<PoolEmpty> CacheSetAsync(PooledBinding binding, CacheSetRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<IPluginDistributedCache>(binding).SetAsync(request.Key, request.Value, Ttl(request), cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<CacheTrySetResponse> CacheTrySetAsync(PooledBinding binding, CacheSetRequest request, CancellationToken cancellationToken)
    {
        var set = await HostEndpoints.Facade<IPluginDistributedCache>(binding).TrySetAsync(request.Key, request.Value, Ttl(request), cancellationToken).ConfigureAwait(false);
        return new CacheTrySetResponse(set);
    }

    private static async Task<PoolEmpty> CacheRemoveAsync(PooledBinding binding, CacheRemoveRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<IPluginDistributedCache>(binding).RemoveAsync(request.Key, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<PushDeviceListResponse> PushListAsync(PooledBinding binding, PushListRequest request, CancellationToken cancellationToken)
    {
        var devices = await HostEndpoints.Facade<IPushDeviceAccess>(binding).GetPushDevicesAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        return new PushDeviceListResponse(devices);
    }

    private static async Task<PoolEmpty> PushDeleteAsync(PooledBinding binding, PushDeleteRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<IPushDeviceAccess>(binding).DeletePushDeviceAsync(request.DeviceId, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static TimeSpan? Ttl(CacheSetRequest request)
    {
        if (request.TtlMs is not { } milliseconds)
        {
            return null;
        }

        if (milliseconds > long.MaxValue / TimeSpan.TicksPerMillisecond || milliseconds < long.MinValue / TimeSpan.TicksPerMillisecond)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The cache lifetime is out of range.");
        }

        return TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);
    }
}
