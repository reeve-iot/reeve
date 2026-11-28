using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DefaultSubFacadeWiring(
    IServiceScopeFactory scopeFactory,
    IConnectionMultiplexer redis,
    IReplicaIdentity replicaIdentity,
    IDeviceStateFeed deviceStateFeed,
    ITypedDeviceStateFeed typedDeviceStateFeed,
    IPluginDeviceOwnershipIndex ownershipIndex,
    SsrfGuard ssrfGuard,
    IOptions<SsrfGuardOptions> ssrfOptions,
    IHostTlsTrust hostTlsTrust,
    ILoggerFactory loggerFactory,
    IClusterMutexProvider mutexes,
    Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCalls holderCalls,
    Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry workloadSessionRegistry,
    Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews observationViews,
    OpenEgressAlerts openEgressAlerts,
    IOptions<PluginEgressOptions> egressOptions) : ISubFacadeWiring
{
    private readonly Lazy<IOutputPluginsByType?> _outputPlugins = new(() =>
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IOutputPluginsByType>();
    });

    private readonly Lazy<IBlockedEgressRecorder?> _blockedEgress = new(() =>
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IBlockedEgressRecorder>();
    });

    internal static readonly IReadOnlySet<string> P3OwnedCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        PluginPermissions.DevicesRead, PluginPermissions.DevicesControl,
        PluginPermissions.PluginsInvoke,
    };

    public IReadOnlyDictionary<Type, object> Wire(
        IReadOnlyCollection<string> effectiveCodes,
        PluginDeviceTypeScope effectiveDeviceTypes,
        PluginEgressScope egress,
        PluginHostServicesContext context)
    {
        var bag = new PluginSubFacadeBag();
        var instanceId = context.InstanceId;
        var deviceService = new ScopeResolvingDeviceService(scopeFactory);
        var connectPolicy = new PluginConnectPolicy(egress, egressOptions.Value.LanOnlyThroughOwnerAddresses);

        foreach (var code in effectiveCodes)
        {
            switch (code)
            {
                case PluginPermissions.HttpOutbound:
                {
                    var ssrf = ssrfOptions.Value;
                    var tlsSubsystem = $"plugin:{context.PluginTypeId}:{context.InstanceId:N}";

                    var guardedInner = ssrfGuard.CreateGuardedHandler(
                        ssrf.ConnectTimeout, ssrf.RequestTimeout,
                        allowAutoRedirect: false,
                        pluginEgress: connectPolicy,
                        tlsSubsystem: tlsSubsystem);
                    HttpMessageHandler PinnedHandler(IReadOnlyDictionary<string, PluginTrustedCertificate> pins) =>
                        ssrfGuard.CreateGuardedHandler(
                            ssrf.ConnectTimeout, ssrf.RequestTimeout,
                            allowAutoRedirect: false,
                            pluginEgress: connectPolicy,
                            trustedCertificates: pins, tlsSubsystem: tlsSubsystem);
                    var egressLogger = loggerFactory.CreateLogger($"Plugin.{context.PluginTypeId}.{context.InstanceId:N}");
                    var sink = new PluginHttpCallSink(
                        egressLogger, openEgressAlerts, context.PluginTypeId, context.InstanceId, _blockedEgress.Value);
                    bag[typeof(IHttpEgress)] = new PooledHttpEgress(
                        egress, context.PluginTypeId, egressLogger, sink, guardedInner, PinnedHandler,
                        egressOptions.Value.MaxResponseContentBufferBytes);
                    bag.Own(guardedInner);
                    break;
                }
                case PluginPermissions.MqttOutbound:
                    bag.AddOwned(typeof(IMqttEgress), new ScopedMqttEgress(
                        replicaIdentity, context.InstanceId,
                        loggerFactory.CreateLogger($"Plugin.Mqtt.{context.PluginTypeId}.{context.InstanceId:N}"),
                        hostTlsTrust,
                        mutexes,
                        new MqttBrokerScope(egress, context.PluginTypeId),
                        new GuardedMqttStreamProvider(ssrfGuard, connectPolicy)));
                    break;
                case PluginPermissions.Cache:
                    bag[typeof(IPluginDistributedCache)] = new PluginDistributedCache(redis, context.InstanceId);
                    break;
                case PluginPermissions.Storage:
                    bag[typeof(IObjectStorageAccess)] = new ScopedObjectStorageAccess(scopeFactory, context.PluginTypeId);
                    break;
                case PluginPermissions.Settings:
                    bag[typeof(ISettingsStoreAccess)] = new ScopedSettingsStoreAccess(scopeFactory, context.PluginTypeId, context.InstanceId,
                        PluginConfigHostFields.ReadBy(context.Requested.Hosts));
                    break;
                case PluginPermissions.ScenesControl:
                    bag[typeof(ISceneControlAccess)] = new ScopedSceneControlAccess(scopeFactory);
                    break;
                case PluginPermissions.UsersPush:
                    bag[typeof(IPushDeviceAccess)] = new ScopedPushDeviceAccess(scopeFactory);
                    break;
                case PluginPermissions.OAuthClient:
                    bag[typeof(IOAuthClientTokenAccess)] = new ScopedOAuthClientTokenAccess(scopeFactory, context.PluginTypeId);
                    break;

                case PluginPermissions.DevicesRead:
                    var stateFeed = new PluginScopedDeviceStateFeed(instanceId, effectiveDeviceTypes, ownershipIndex, deviceStateFeed,
                        loggerFactory.CreateLogger<PluginScopedDeviceStateFeed>());
                    var typedStateFeed = new PluginScopedTypedDeviceStateFeed(instanceId, effectiveDeviceTypes, ownershipIndex, typedDeviceStateFeed,
                        loggerFactory.CreateLogger<PluginScopedTypedDeviceStateFeed>());
                    bag.AddOwned(typeof(IDeviceReadAccess), stateFeed);
                    bag.AddOwned(typeof(IDeviceReadAccess), typedStateFeed);
                    bag[typeof(IDeviceReadAccess)] = new PluginDeviceReadAccess(
                        instanceId, context.SystemUserId, effectiveDeviceTypes, ownershipIndex, deviceService,
                        stateFeed,
                        typedStateFeed,
                        new InfrastructurePluginDeviceMetadata(instanceId, effectiveDeviceTypes, ownershipIndex, scopeFactory, hostView: instanceId == MatterBridgeWellKnownIds.MatterBridge));
                    break;
                case PluginPermissions.DevicesControl:
                    bag[typeof(IDeviceControlAccess)] = new PluginDeviceControlAccess(
                        instanceId, context.SystemUserId, effectiveDeviceTypes, ownershipIndex, deviceService);
                    break;
                case PluginPermissions.DevicesEventsWrite:
                    using (var scope = scopeFactory.CreateScope())
                        bag[typeof(IDeviceEventContribution)] = new PluginDeviceEventContribution(
                            instanceId, effectiveDeviceTypes, ownershipIndex,
                            scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>(),
                            context.DeviceEvents as IContributedDeviceEventSink, context.Logger);
                    break;
                case PluginPermissions.PluginsInvoke:
                    using (var scope = scopeFactory.CreateScope())
                        bag[typeof(IPeerPluginInvoke)] = new PluginPeerInvokeAccess(
                            instanceId,
                            scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>(),
                            new PluginAuditSink(scopeFactory, context.PluginTypeId, instanceId));
                    break;
                case PluginPermissions.WorkloadsCommand:
                    bag[typeof(IWorkloadCommandSender)] = new WorkloadCommandSender(
                        instanceId,
                        new ScopeResolvingWorkloadInstanceRepository(scopeFactory),
                        workloadSessionRegistry);
                    bag[typeof(IWorkloadObservationView)] = observationViews.For(instanceId);
                    break;
            }
        }

        bag[typeof(IPluginConnectionOwnership)] = new PluginConnectionOwnership(mutexes, holderCalls, context.PluginTypeId, context.InstanceId);

        bag[typeof(IWorkloadEndpointResolver)] = new WorkloadEndpointResolver(
            instanceId, new ScopeResolvingWorkloadInstanceRepository(scopeFactory));

        bag[typeof(IHostTlsTrust)] = hostTlsTrust;

        if (_outputPlugins.Value is { } outputPlugins)
            bag[typeof(IOutputPluginLocator)] = new OwnTypeOutputPluginLocator(outputPlugins, context.PluginTypeId);

        return bag;
    }
}


internal sealed class PooledHttpEgress(
    PluginEgressScope egress,
    string pluginTypeId,
    ILogger logger,
    IHttpCallSink callSink,
    HttpMessageHandler guardedInner,
    Func<IReadOnlyDictionary<string, PluginTrustedCertificate>, HttpMessageHandler> pinnedHandlerFactory,
    long maxResponseContentBufferBytes) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        options ??= new PluginHttpClientOptions();

        var usePinned = options.TrustedCertificates is { Count: > 0 };
        var inner = usePinned ? pinnedHandlerFactory(options.TrustedCertificates!) : guardedInner;

        var client = new HttpClient(Chain(egress, pluginTypeId, logger, callSink, inner), disposeHandler: usePinned)
        {
            MaxResponseContentBufferSize = maxResponseContentBufferBytes,
        };
        if (options.Timeout is { } timeout) client.Timeout = timeout;
        return client;
    }

    internal static HttpMessageHandler Chain(
        PluginEgressScope egress, string pluginTypeId, ILogger logger, IHttpCallSink callSink,
        HttpMessageHandler guardedInner)
    {
        var versionCap = new TcpHttpVersionHandler { InnerHandler = guardedInner };
        var allowlist = new PluginEgressAllowlistHandler(egress, pluginTypeId, logger) { InnerHandler = versionCap };
        var logging = new LoggingHttpHandler(callSink, HttpCallPathPolicy.Redacted) { InnerHandler = allowlist };
        return new SafeRedirectHandler { InnerHandler = logging };
    }
}

internal sealed class TcpHttpVersionHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Version >= System.Net.HttpVersion.Version30 || request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher)
        {
            request.Version = System.Net.HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
        return base.SendAsync(request, cancellationToken);
    }
}

internal sealed class ScopedMqttEgress(
    IReplicaIdentity replicaIdentity, Guid instanceId, ILogger logger,
    IHostTlsTrust hostTlsTrust,
    IClusterMutexProvider availabilityLeaderProvider,
    MqttBrokerScope brokerScope,
    MQTTnet.Channel.IMqttClientStreamProvider brokerStream) : IMqttEgress, IAsyncDisposable
{
    private readonly ConcurrentDictionary<TrackedMqttConnection, byte> connections = new();
    private readonly object lifecycleLock = new();
    private int disposed;
    internal int PendingConnections => connections.Count;
    public IMqttConnection CreateMqttConnection(MqttConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        brokerScope.Admit(options, logger);
        lock (lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            var connection = new TrackedMqttConnection(new MqttConnection(options, replicaIdentity.ReplicaId, instanceId, logger, hostTlsTrust, availabilityLeaderProvider, brokerStream), this);
            connections.TryAdd(connection, 0);
            return connection;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (lifecycleLock)
        {
            if (disposed != 0) return;
            disposed = 1;
        }
        foreach (var connection in connections.Keys) await connection.DisposeAsync().ConfigureAwait(false);
    }

    private void Forget(TrackedMqttConnection connection) => connections.TryRemove(connection, out _);

    private sealed class TrackedMqttConnection(IMqttConnection inner, ScopedMqttEgress owner) : IMqttConnection
    {
        private int disposed;
        public bool IsConnected => inner.IsConnected;
        public Task ConnectAsync(CancellationToken cancellationToken) => inner.ConnectAsync(cancellationToken);
        public Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken) => inner.PublishAsync(message, cancellationToken);
        public Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken) => inner.SubscribeAsync(subscription, cancellationToken);
        public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken) => inner.UnsubscribeAsync(topicFilter, cancellationToken);
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            owner.Forget(this);
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class MqttBrokerScope(PluginEgressScope scope, string pluginTypeId)
{
    public void Admit(MqttConnectionOptions options, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            throw new PluginEgressNotAllowedException($"a broker was not named ({pluginTypeId})");
        }

        var port = MqttTopicHelpers.ResolvePort(options.Port, options.UseTls);
        if (!scope.Admits(options.Host, port))
        {
            logger.LogWarning(
                "Plugin '{PluginTypeId}' MQTT egress to broker {Host}:{Port} denied: not on the granted "
              + "network allowlist.", pluginTypeId, options.Host, port);
            throw new PluginEgressNotAllowedException(options.Host);
        }
    }
}

internal sealed class ScopedObjectStorageAccess(IServiceScopeFactory scopeFactory, string pluginTypeId) : IObjectStorageAccess
{
    public IObjectStorage Storage { get; } = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);
}

internal sealed class ScopedSettingsStoreAccess(
    IServiceScopeFactory scopeFactory, string ownerPluginTypeId, Guid ownInstanceId, IReadOnlySet<string> configHostFields) : ISettingsStoreAccess
{
    public async Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await action(OwnerScoped(scope.ServiceProvider), ct);
    }

    public async Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await action(OwnerScoped(scope.ServiceProvider), ct);
    }

    private OwnerScopedIntegrationSettingsStore OwnerScoped(IServiceProvider services) => new(
        services.GetRequiredService<IIntegrationSettingsStore>(),
        ownerPluginTypeId,
        ownInstanceId,
        services.GetRequiredService<ReeveDbContext>(),
        services.GetRequiredService<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
        configHostFields);
}

internal sealed class OwnerScopedIntegrationSettingsStore(
    IIntegrationSettingsStore inner,
    string ownerPluginTypeId,
    Guid ownInstanceId,
    ReeveDbContext db,
    Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator writeCoordinator,
    IReadOnlySet<string> configHostFields) : IIntegrationSettingsStore
{
    public async Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await EnsureInstanceAsync(instanceId, cancellationToken);
        return await inner.GetInstanceConfigAsync(instanceId, cancellationToken);
    }

    public async Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        await EnsureInstanceAsync(instanceId, cancellationToken);
        await WriteKeepingHostFieldsAsync(instanceId, config,
            ct => inner.SaveInstanceConfigAsync(instanceId, config, sensitiveFieldNames, updatedAtUtc, ct), cancellationToken);
    }

    public async Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await EnsureInstanceAsync(instanceId, cancellationToken);
        await WriteKeepingHostFieldsAsync(instanceId, new Dictionary<string, string>(),
            ct => inner.DeleteInstanceConfigAsync(instanceId, ct), cancellationToken);
    }

    private Task WriteKeepingHostFieldsAsync(
        Guid instanceId, IReadOnlyDictionary<string, string> written, Func<CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        if (configHostFields.Count == 0)
        {
            return write(cancellationToken);
        }
        return writeCoordinator.ExecuteAsync(instanceId, async (_, ct) =>
        {
            var stored = await inner.GetInstanceConfigAsync(instanceId, ct);
            var changed = PluginConfigHostFields.Changed(configHostFields, stored, written);
            if (changed.Count > 0)
            {
                throw new PluginPermissionDeniedException(PluginConfigHostFields.WriteRefusedCode,
                    $"settings fields read by a config host token: {string.Join(", ", changed)}");
            }
            await write(ct);
        }, cancellationToken);
    }

    public async Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        var storedKey = await StoredKeyAsync(integrationKey, cancellationToken);
        await inner.SaveValueAsync(storedKey, settingKey, value, updatedAtUtc, cancellationToken);
    }

    public async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
    {
        var storedKey = await StoredKeyAsync(integrationKey, cancellationToken);
        return await inner.GetValueAsync<TValue>(storedKey, settingKey, cancellationToken);
    }

    private async Task EnsureInstanceAsync(Guid instanceId, CancellationToken ct)
    {
        if (instanceId == ownInstanceId)
        {
            return;
        }
        var ownedBySameType = await db.PluginInstances.AsNoTracking()
            .AnyAsync(i => i.Id == instanceId && i.PluginTypeId == ownerPluginTypeId, ct);
        if (!ownedBySameType)
        {
            throw new PluginPermissionDeniedException(PluginPermissions.Settings, "settings instance not owned by this plugin type");
        }
    }

    private async Task<string> StoredKeyAsync(string integrationKey, CancellationToken ct)
    {
        if (string.Equals(integrationKey, ownerPluginTypeId, StringComparison.OrdinalIgnoreCase))
        {
            return PluginSettingsKey.ForType(ownerPluginTypeId);
        }
        if (Guid.TryParseExact(integrationKey, "N", out var asInstanceId))
        {
            await EnsureInstanceAsync(asInstanceId, ct);
            return integrationKey;
        }
        throw new PluginPermissionDeniedException(PluginPermissions.Settings, "settings key not owned by this plugin");
    }
}

internal sealed class ScopedSceneControlAccess(IServiceScopeFactory scopeFactory) : ISceneControlAccess
{
    public async Task WithSceneServiceAsync(Func<ISceneService, CancellationToken, Task> action, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISceneService>();
        await action(service, ct);
    }

    public async Task<T> WithSceneServiceAsync<T>(Func<ISceneService, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISceneService>();
        return await action(service, ct);
    }
}

internal sealed class ScopedPushDeviceAccess(IServiceScopeFactory scopeFactory) : IPushDeviceAccess
{
    public async Task<IReadOnlyList<PushDeviceInfo>> GetPushDevicesAsync(Guid userId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.UserPushDevices
            .Where(d => d.UserId == userId)
            .Select(d => new PushDeviceInfo { Id = d.Id, Platform = d.Platform, Token = d.Token })
            .ToListAsync(ct);
    }

    public async Task DeletePushDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.UserPushDevices.Where(d => d.Id == deviceId).ExecuteDeleteAsync(ct);
    }
}

internal sealed class ScopedOAuthClientTokenAccess(IServiceScopeFactory scopeFactory, string ownerPluginTypeId) : IOAuthClientTokenAccess
{
    public async Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var ownsInstance = await db.PluginInstances.AsNoTracking()
            .AnyAsync(i => i.Id == pluginInstanceId && i.PluginTypeId == ownerPluginTypeId, ct);
        if (!ownsInstance) return null;
        var store = scope.ServiceProvider.GetRequiredService<IPluginOAuthClientTokenStore>();
        return await store.GetAsync(pluginInstanceId, ct);
    }
}

internal sealed class ScopeResolvingDeviceService(IServiceScopeFactory scopeFactory) : IDeviceService
{
    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetTypedDevicesAsync(Guid userId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDevicesAsync(userId, ct);
    }

    public async Task<TypedDeviceDetailResponse> GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDeviceAsync(userId, deviceId, ct);
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDevicesBulkAsync(userId, deviceIds, ct);
    }

    public async Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid userId, Guid deviceId, DeviceHistoryQuery query, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetDeviceHistoryAsync(userId, deviceId, query, ct);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SendCanonicalCommandAsync(userId, deviceId, request, ct, idempotencyKey);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandFromValuesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken ct = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SendCanonicalCommandFromValuesAsync(userId, deviceId, values, ct, idempotencyKey);
    }

    public async Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SetRawPropertiesAsync(userId, deviceId, properties, ct, idempotencyKey);
    }
}

internal sealed class ScopeResolvingWorkloadInstanceRepository(IServiceScopeFactory scopeFactory)
    : Reeve.Workloads.Abstractions.IWorkloadInstanceRepository
{
    public async Task<IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>> ListByPluginInstanceAsync(
        Guid pluginInstanceId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>()
            .ListByPluginInstanceAsync(pluginInstanceId, cancellationToken);
    }

    private static NotSupportedException Unsupported([System.Runtime.CompilerServices.CallerMemberName] string member = "")
        => new($"The workloads.command facade repository adapter only supports ListByPluginInstanceAsync (called '{member}').");

    public Task<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task<IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>> ListByStateAsync(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState state, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task<IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) => throw Unsupported();
    public Task<IReadOnlyDictionary<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) => throw Unsupported();
    public Task AddAsync(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task UpdateAsync(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task DeleteAsync(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance, CancellationToken cancellationToken = default) => throw Unsupported();
}
