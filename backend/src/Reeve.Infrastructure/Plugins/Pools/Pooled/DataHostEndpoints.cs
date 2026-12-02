using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class DataHostEndpoints(HostEndpoints endpoints, PooledInstances instances) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(session, replicaId, HostTargets.ScenesList, json.InstanceRef, json.SceneListResponse, request => request.InstanceId, ScenesListAsync);
        endpoints.Handle(session, replicaId, HostTargets.ScenesActivate, json.ScenesActivateRequest, empty, request => request.InstanceId, ScenesActivateAsync);
        endpoints.Handle(session, replicaId, HostTargets.SettingsConfigGet, json.SettingsConfigGetRequest, json.SettingsConfigResponse, request => request.InstanceId, ConfigGetAsync);
        endpoints.Handle(session, replicaId, HostTargets.SettingsConfigSave, json.SettingsConfigSaveRequest, empty, request => request.InstanceId, ConfigSaveAsync);
        endpoints.Handle(session, replicaId, HostTargets.SettingsConfigDelete, json.SettingsConfigDeleteRequest, empty, request => request.InstanceId, ConfigDeleteAsync);
        endpoints.Handle(session, replicaId, HostTargets.SettingsValueGet, json.SettingsValueGetRequest, json.SettingsValueResponse, request => request.InstanceId, ValueGetAsync);
        endpoints.Handle(session, replicaId, HostTargets.SettingsValueSave, json.SettingsValueSaveRequest, empty, request => request.InstanceId, ValueSaveAsync);
        endpoints.Handle(session, replicaId, HostTargets.OAuthTokensGet, json.OAuthTokensGetRequest, json.OAuthTokensResponse, request => request.InstanceId, TokensGetAsync);
        endpoints.Handle(session, replicaId, HostTargets.OAuthRefreshContextSet, json.OAuthRefreshContextSetRequest, empty, request => request.InstanceId, RefreshContextSetAsync);
        endpoints.Handle(session, replicaId, HostTargets.OAuthRefreshContextClear, json.InstanceRef, empty, request => request.InstanceId, RefreshContextClearAsync);
        endpoints.Handle(session, replicaId, HostTargets.CacheGet, json.CacheGetRequest, json.CacheValueResponse, request => request.InstanceId, CacheGetAsync);
        endpoints.Handle(session, replicaId, HostTargets.CacheGetDelete, json.CacheGetRequest, json.CacheValueResponse, request => request.InstanceId, CacheGetDeleteAsync);
        endpoints.Handle(session, replicaId, HostTargets.CacheSet, json.CacheSetRequest, empty, request => request.InstanceId, CacheSetAsync);
        endpoints.Handle(session, replicaId, HostTargets.CacheTrySet, json.CacheSetRequest, json.CacheTrySetResponse, request => request.InstanceId, CacheTrySetAsync);
        endpoints.Handle(session, replicaId, HostTargets.CacheRemove, json.CacheRemoveRequest, empty, request => request.InstanceId, CacheRemoveAsync);
        endpoints.Handle(session, replicaId, HostTargets.PushList, json.PushListRequest, json.PushDeviceListResponse, request => request.InstanceId, PushListAsync);
        endpoints.Handle(session, replicaId, HostTargets.PushDelete, json.PushDeleteRequest, empty, request => request.InstanceId, PushDeleteAsync);
    }

    private static async Task<SceneListResponse> ScenesListAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken)
    {
        var scenes = await HostEndpoints.Facade<ISceneControlAccess>(binding)
            .WithSceneServiceAsync<IReadOnlyCollection<SceneSummaryResponse>>((service, token) => service.GetScenesAsync(token), cancellationToken)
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

    private Task<PoolEmpty> RefreshContextSetAsync(PooledBinding binding, OAuthRefreshContextSetRequest request, CancellationToken cancellationToken)
    {
        PooledOAuthRefreshContexts.Set(binding.InstanceId, request.Context);
        if (!ReferenceEquals(instances.Find(binding.InstanceId, binding.ReplicaId), binding))
        {
            PooledOAuthRefreshContexts.Clear(binding.InstanceId);
        }

        return Task.FromResult(new PoolEmpty());
    }

    private static Task<PoolEmpty> RefreshContextClearAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken)
    {
        PooledOAuthRefreshContexts.Clear(binding.InstanceId);
        return Task.FromResult(new PoolEmpty());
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
