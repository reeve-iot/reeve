using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.PluginObservation;

public sealed class ObserveHostServices(string replicaId, bool owns, ILogger logger, ObserveEffects effects)
    : IPluginHostServices, IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public ObserveEffects Effects => effects;

    public IPluginAuditSink AuditSink { get; } = new Audit(effects);
    public IDeviceEventSink DeviceEvents { get; } = new EventSink(effects);
    public IMemoryCache Cache => _cache;
    public ILogger Logger => logger;
    public IPluginIssueRegistry IssueRegistry { get; } = new Issues(effects);
    public IPluginDataProtector DataProtector { get; } = new PassThroughProtector();
    public string ReplicaId => replicaId;

    public IReadOnlyCollection<string> GrantedPermissions { get; } = [.. PluginPermissions.All];

    public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.AllTypes;

    public T? TryGet<T>() where T : class => Facade(typeof(T)) as T;

    public bool Has<T>() where T : class => TryGet<T>() is not null;

    public void Dispose() => _cache.Dispose();

    private object? Facade(Type contract)
    {
        if (contract == typeof(IDeviceReadAccess)) return new DeviceReads(effects);
        if (contract == typeof(IDeviceControlAccess)) return new DeviceControl(effects);
        if (contract == typeof(IDeviceEventContribution)) return new EventContribution(effects);
        if (contract == typeof(ISceneControlAccess)) return new Scenes(effects);
        if (contract == typeof(ISettingsStoreAccess)) return new Settings(effects);
        if (contract == typeof(IOAuthClientTokenAccess)) return new OAuthTokens();
        if (contract == typeof(IHttpEgress)) return new Http(effects);
        if (contract == typeof(IPluginDistributedCache)) return new DistributedCache(effects);
        if (contract == typeof(IObjectStorageAccess)) return new StorageAccess(effects);
        if (contract == typeof(IPeerPluginInvoke)) return new Peers(effects);
        if (contract == typeof(IPushDeviceAccess)) return new PushDevices(effects);
        if (contract == typeof(IWorkloadCommandSender)) return new Commands(effects, owns);
        if (contract == typeof(IWorkloadObservationView)) return new ObservationView(effects);
        return null;
    }

    private sealed class Audit(ObserveEffects effects) : IPluginAuditSink
    {
        public Task WriteAsync(string action, string entityType, Guid? entityId = null, Guid? actorUserId = null,
            object? metadata = null, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{nameof(IPluginAuditSink)}.{nameof(WriteAsync)}");
    }

    private sealed class EventSink(ObserveEffects effects) : IDeviceEventSink
    {
        private const string Sink = nameof(IDeviceEventSink);

        public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceDiscoveredAsync)}");

        public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceRemovedAsync)}");

        public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceStateChangedAsync)}");

        public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload,
            CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceStateChangedAsync)}");

        public Task DeviceCapabilitiesChangedAsync(string deviceSourceId, CapabilityAvailabilityDescriptor descriptor,
            CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceCapabilitiesChangedAsync)}");

        public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceAvailabilityChangedAsync)}");

        public Task DeviceEventOccurredAsync(string deviceSourceId, DeviceEventOccurredEvent @event, string? rawPayload = null,
            DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{Sink}.{nameof(DeviceEventOccurredAsync)}");
    }

    private sealed class Issues(ObserveEffects effects) : IPluginIssueRegistry
    {
        public Task RaiseIssueAsync(string code, IssueSeverity severity, string message, string? fixHint = null,
            string? repairFlowId = null, IReadOnlyDictionary<string, object?>? metadata = null,
            CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{nameof(IPluginIssueRegistry)}.{nameof(RaiseIssueAsync)}");

        public Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken) =>
            effects.EffectTask($"{nameof(IPluginIssueRegistry)}.{nameof(RaiseIssueAsync)}");

        public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{nameof(IPluginIssueRegistry)}.{nameof(ClearIssueAsync)}");

        public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) =>
            effects.EffectTask($"{nameof(IPluginIssueRegistry)}.{nameof(ClearIssueAsync)}");
    }

    private sealed class PassThroughProtector : IPluginDataProtector
    {
        public byte[] Protect(byte[] plaintext) => [.. plaintext];
        public byte[] Unprotect(byte[] protectedData) => [.. protectedData];
    }

    private sealed class DeviceReads(ObserveEffects effects) : IDeviceReadAccess
    {
        public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);

        public Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId, CancellationToken ct) =>
            Task.FromResult<TypedDeviceDetailResponse?>(null);

        public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);

        public Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetVisibleDevicesForUserAsync(Guid userId,
            IReadOnlyCollection<Guid> deviceIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<TypedDeviceDetailResponse>>([]);

        public IDeviceStateFeed StateFeed { get; } = new StateFeedStub();
        public ITypedDeviceStateFeed TypedStateFeed { get; } = new TypedStateFeedStub();
        public IPluginDeviceMetadata DeviceMetadata { get; } = new Metadata(effects);
    }

    private sealed class StateFeedStub : IDeviceStateFeed
    {
        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) { }
        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) { }
    }

    private sealed class TypedStateFeedStub : ITypedDeviceStateFeed
    {
        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) { }
        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) { }
    }

    private sealed class Metadata(ObserveEffects effects) : IPluginDeviceMetadata
    {
        private const string Store = nameof(IPluginDeviceMetadata);

        public Task<JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct) => Task.FromResult<JsonDocument?>(null);

        public Task SetAsync(Guid logicalDeviceId, JsonDocument? metadata, CancellationToken ct) =>
            effects.EffectTask($"{Store}.{nameof(SetAsync)}");

        public Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct) =>
            effects.EffectTask($"{Store}.{nameof(DeleteAsync)}");

        public Task<IReadOnlyDictionary<Guid, JsonDocument?>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(new Dictionary<Guid, JsonDocument?>());
    }

    private sealed class EventContribution(ObserveEffects effects) : IDeviceEventContribution
    {
        public Task<bool> ContributeEventAsync(Guid deviceId, DeviceEventOccurredEvent @event, DateTimeOffset? observedAtUtc,
            CancellationToken ct) =>
            effects.EffectTask($"{nameof(IDeviceEventContribution)}.{nameof(ContributeEventAsync)}", false);
    }

    private sealed class DeviceControl(ObserveEffects effects) : IDeviceControlAccess
    {
        private const string Control = nameof(IDeviceControlAccess);

        public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, CanonicalDeviceCommandRequest request,
            CancellationToken ct) =>
            effects.EffectTask<DeviceCommandResponse>($"{Control}.{nameof(SendCanonicalCommandAsync)}", null!);

        public Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid deviceId,
            IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct) =>
            effects.EffectTask<DeviceCommandResponse>($"{Control}.{nameof(SetRawPropertiesAsync)}", null!);

        public Task<DeviceCommandResponse> SendCanonicalCommandForUserAsync(Guid userId, Guid deviceId,
            CanonicalDeviceCommandRequest request, CancellationToken ct) =>
            effects.EffectTask<DeviceCommandResponse>($"{Control}.{nameof(SendCanonicalCommandForUserAsync)}", null!);
    }

    private sealed class Scenes(ObserveEffects effects) : ISceneControlAccess
    {
        private readonly Scene _service = new(effects);

        public Task WithSceneServiceAsync(Func<ISceneService, CancellationToken, Task> action, CancellationToken ct) =>
            action(_service, ct);

        public Task<T> WithSceneServiceAsync<T>(Func<ISceneService, CancellationToken, Task<T>> action, CancellationToken ct) =>
            action(_service, ct);
    }

    private sealed class Scene(ObserveEffects effects) : ISceneService
    {
        public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([]);

        public Task ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{nameof(ISceneService)}.{nameof(ActivateSceneAsync)}");
    }

    private sealed class Settings(ObserveEffects effects) : ISettingsStoreAccess
    {
        private readonly SettingsStore _service = new(effects);

        public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) =>
            action(_service, ct);

        public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action,
            CancellationToken ct) =>
            action(_service, ct);
    }

    private sealed class SettingsStore(ObserveEffects effects) : IIntegrationSettingsStore
    {
        private const string Store = nameof(IIntegrationSettingsStore);

        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.Ordinal));

        public Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config,
            IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{Store}.{nameof(SaveInstanceConfigAsync)}");

        public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            effects.EffectTask($"{Store}.{nameof(DeleteInstanceConfigAsync)}");

        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Store}.{nameof(SaveValueAsync)}");

        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken) =>
            Task.FromResult<TValue?>(default);

        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value,
            JsonTypeInfo<TValue> typeInfo, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken) =>
            effects.EffectTask($"{Store}.{nameof(SaveValueAsync)}");

        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey,
            JsonTypeInfo<TValue> typeInfo, CancellationToken cancellationToken) =>
            Task.FromResult<TValue?>(default);
    }

    private sealed class OAuthTokens : IOAuthClientTokenAccess
    {
        public Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken ct) =>
            Task.FromResult<OAuthClientTokenSet?>(null);
    }

    private sealed class Http(ObserveEffects effects) : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
            effects.Effect($"{nameof(IHttpEgress)}.{nameof(CreateHttpClient)}", new HttpClient());
    }

    private sealed class DistributedCache(ObserveEffects effects) : IPluginDistributedCache
    {
        private const string Kv = nameof(IPluginDistributedCache);

        public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) =>
            effects.EffectTask($"{Kv}.{nameof(SetAsync)}");

        public Task<string?> GetDeleteAsync(string key, CancellationToken ct) =>
            effects.EffectTask<string?>($"{Kv}.{nameof(GetDeleteAsync)}", null);

        public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) =>
            effects.EffectTask($"{Kv}.{nameof(TrySetAsync)}", false);

        public Task RemoveAsync(string key, CancellationToken ct) => effects.EffectTask($"{Kv}.{nameof(RemoveAsync)}");
    }

    private sealed class StorageAccess(ObserveEffects effects) : IObjectStorageAccess
    {
        public IObjectStorage Storage { get; } = new Objects(effects);
    }

    private sealed class Objects(ObserveEffects effects) : IObjectStorage
    {
        private const string Store = nameof(IObjectStorage);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(false);

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<ObjectMetadata?>(null);

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default) =>
            effects.EffectTask($"{Store}.{nameof(PutBytesAsync)}");

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(null);

        public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null,
            CancellationToken ct = default) =>
            effects.EffectTask($"{Store}.{nameof(PutStreamAsync)}");

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            effects.EffectTask($"{Store}.{nameof(DeleteAsync)}", false);

        public IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, CancellationToken ct = default) =>
            AsyncEnumerable.Empty<string>();

        public ObjectStorageLimits Limits { get; } = new(50L * 1024 * 1024);
    }

    private sealed class Peers(ObserveEffects effects) : IPeerPluginInvoke
    {
        public IReadOnlyCollection<PeerPluginRef> GetPeers() => [];

        public Task<string> InvokeAsync(string pluginTypeId, string payload, Guid? instanceId = null, CancellationToken ct = default) =>
            effects.EffectTask($"{nameof(IPeerPluginInvoke)}.{nameof(InvokeAsync)}", string.Empty);
    }

    private sealed class PushDevices(ObserveEffects effects) : IPushDeviceAccess
    {
        public Task<IReadOnlyList<PushDeviceInfo>> GetPushDevicesAsync(Guid userId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PushDeviceInfo>>([]);

        public Task DeletePushDeviceAsync(Guid deviceId, CancellationToken ct) =>
            effects.EffectTask($"{nameof(IPushDeviceAccess)}.{nameof(DeletePushDeviceAsync)}");
    }

    private sealed class Commands(ObserveEffects effects, bool owns) : IWorkloadCommandSender
    {
        private const string Sender = nameof(IWorkloadCommandSender);

        public ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command,
            CancellationToken ct = default) =>
            effects.EffectValueTask($"{Sender}.{nameof(SendAdapterCommandAsync)}", WorkloadCommandDispatch.NoTarget);

        public Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(string workloadId, AdapterCommand command,
            TimeSpan timeout, CancellationToken ct = default) =>
            effects.EffectTask($"{Sender}.{nameof(SendAdapterCommandAndAwaitAsync)}", WorkloadCommandAwaitResult.NoTarget);

        public ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default) =>
            ValueTask.FromResult(owns ? WorkloadSessionOwnership.Local : WorkloadSessionOwnership.Remote);
    }

    private sealed class ObservationView(ObserveEffects effects) : IWorkloadObservationView
    {
        private static readonly ObservationFreshness Replicated =
            new(ObservationAvailability.Replicated, Complete: true, BehindOwner: TimeSpan.Zero, OwnerPaused: false);

        public ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default) =>
            ValueTask.FromResult(Replicated);

        public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
            ValueTask.FromResult(Replicated);

        public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) =>
            effects.EffectValueTask($"{nameof(IWorkloadObservationView)}.{nameof(RequestCheckpointAsync)}");
    }
}
