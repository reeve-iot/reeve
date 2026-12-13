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
using Reeve.Egress;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using StackExchange.Redis;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DefaultSubFacadeWiring(
    IServiceScopeFactory scopeFactory,
    IConnectionMultiplexer redis,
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
    IOptions<PluginEgressOptions> egressOptions,
    PooledFeedStateReceiver foreignFeeds,
    IPoolHostRule poolHostRule,
    Func<PluginRegistry> registry) : ISubFacadeWiring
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
                    var tlsSubsystem = PluginEgressGate.TlsSubsystemOf(context.PluginTypeId, context.InstanceId);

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
                        egressLogger, openEgressAlerts, context.PluginTypeId, context.PluginInstanceId,
                        _blockedEgress.Value);
                    bag[typeof(IHttpEgress)] = new PooledHttpEgress(
                        egress, context.PluginTypeId, egressLogger, sink, guardedInner, PinnedHandler,
                        egressOptions.Value.MaxResponseContentBufferBytes);
                    bag.Own(guardedInner);
                    bag[typeof(PluginEgressGate)] = new PluginEgressGate(
                        connectPolicy, context.PluginTypeId, context.InstanceId, context.PluginInstanceId, egressLogger,
                        openEgressAlerts, _blockedEgress.Value, egressOptions.Value.MaxResponseContentBufferBytes);
                    break;
                }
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
                    var singleCopy = poolHostRule.SingleCopyFor(registry().Find(context.PluginTypeId));
                    var stateFeed = new PluginScopedDeviceStateFeed(
                        instanceId, effectiveDeviceTypes, ownershipIndex,
                        singleCopy ? new MergedDeviceStateFeed(deviceStateFeed, foreignFeeds.State) : deviceStateFeed,
                        loggerFactory.CreateLogger<PluginScopedDeviceStateFeed>());
                    var typedStateFeed = new PluginScopedTypedDeviceStateFeed(
                        instanceId, effectiveDeviceTypes, ownershipIndex,
                        singleCopy ? new MergedTypedDeviceStateFeed(typedDeviceStateFeed, foreignFeeds.Typed) : typedDeviceStateFeed,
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
                            context.PluginTypeId,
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
    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetTypedDevicesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDevicesAsync(userId, cancellationToken);
    }

    public async Task<TypedDeviceDetailResponse> GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDeviceAsync(userId, deviceId, cancellationToken);
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDevicesBulkAsync(userId, deviceIds, cancellationToken);
    }

    public async Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid userId, Guid deviceId, DeviceHistoryQuery query, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetDeviceHistoryAsync(userId, deviceId, query, cancellationToken);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SendCanonicalCommandAsync(userId, deviceId, request, cancellationToken, idempotencyKey);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandFromValuesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SendCanonicalCommandFromValuesAsync(userId, deviceId, values, cancellationToken, idempotencyKey);
    }

    public async Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default, string? idempotencyKey = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceService>().SetRawPropertiesAsync(userId, deviceId, properties, cancellationToken, idempotencyKey);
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
