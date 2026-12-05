using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmTriggerProxy : ITriggerPlugin, IGrantScopedPlugin
{
    private readonly IWasmRuntime _runtime;
    private readonly string _wasmPath;
    private readonly WasmPluginDescriptor _descriptor;
    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly string _pluginTypeId;
    private readonly PluginManifestPermissions _requested;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Guid _instanceId;
    private readonly ILogger _logger;

    private IWasmModule? _module;
    private WasmEventPump? _pump;
    private Func<TypedDeviceSnapshot, CancellationToken, Task>? _handler;
    private ITypedDeviceStateFeed? _subscribedFeed;
    private TriggerContext? _context;
    private IPluginHostServices? _hostServices;
    private PluginGrantSnapshot? _grantSnapshot;
    private bool _grantIsProvisional;
    private Reeve.Cluster.IGeneration? _builtOn;
    private volatile bool _disposed;

    PluginGrantSnapshot? IGrantScopedPlugin.GrantSnapshot => _grantSnapshot;

    void IGrantScopedPlugin.BuildOn(Reeve.Cluster.IGeneration? builtOn) => _builtOn = builtOn;

    public WasmTriggerProxy(
        IWasmRuntime runtime,
        string wasmPath,
        WasmPluginDescriptor descriptor,
        IReadOnlyDictionary<string, string> config,
        string pluginTypeId,
        PluginManifestPermissions requested,
        IServiceScopeFactory scopeFactory,
        ILogger logger)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ArgumentException.ThrowIfNullOrWhiteSpace(wasmPath);
        _wasmPath = wasmPath;
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        _pluginTypeId = pluginTypeId;
        _requested = requested ?? throw new ArgumentNullException(nameof(requested));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _instanceId = Guid.TryParse(config.GetValueOrDefault(TriggerSyncRunner.ReservedTriggerIdKey), out var triggerId)
            ? triggerId
            : Guid.NewGuid();
    }

    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pump is not null)
        {
            throw new InvalidOperationException("WasmTriggerProxy is already started.");
        }

        _context = context ?? throw new ArgumentNullException(nameof(context));

        var host = await BuildGrantScopedHostAsync(cancellationToken).ConfigureAwait(false);
        _hostServices = host;

        _module = _runtime.LoadModule(_wasmPath, new WasmModuleOptions
        {
            HostServices = host,
            InstanceId = _instanceId,
            Config = _config,
            SensitiveConfigKeys = BuildSensitiveConfigKeys(),
        });

        await _runtime.CallAsync(_module, "describe", string.Empty, cancellationToken).ConfigureAwait(false);

        _pump = new WasmEventPump(
            _runtime,
            _module,
            new WasmEventPumpOptions(),
            onResult: OnDecisionAsync,
            onError: (ev, ex) => _logger.LogWarning(
                ex, "WASM trigger '{PluginTypeId}' on_event delivery failed for event {Event}.", _pluginTypeId, ev));

        _handler = (snapshot, _) =>
        {
            var pump = _pump;
            if (pump is null)
            {
                return Task.CompletedTask;
            }

            if (!pump.Enqueue(JsonSerializer.Serialize(new TriggerEvent("device-state", snapshot), WasmAbi.Json)))
            {
                _logger.LogWarning(
                    "WASM trigger '{PluginTypeId}' dropped a device-state event (pump full, {Dropped} dropped so far).",
                    _pluginTypeId, pump.DroppedCount);
            }

            return Task.CompletedTask;
        };

        if (host.TryGet<IDeviceReadAccess>()?.TypedStateFeed is { } grantedFeed)
        {
            grantedFeed.Subscribe(_handler);
            _subscribedFeed = grantedFeed;
        }
        else
        {
            _logger.LogWarning(
                "WASM trigger '{PluginTypeId}' armed without devices.read; it receives no device-state events.",
                _pluginTypeId);
        }

        var grantSnapshot = PluginGrantSnapshot.Of(host);
        _grantSnapshot = grantSnapshot is null || !_grantIsProvisional
            ? grantSnapshot
            : grantSnapshot with { ResolveProvisionalAsync = ResolveGrantIdentityAsync };
    }

    private async Task<IPluginHostServices> BuildGrantScopedHostAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var hostServicesFactory = sp.GetRequiredService<IPluginHostServicesFactory>();
        var systemUserResolver = sp.GetRequiredService<IPluginSystemUserResolver>();

        Guid repositoryId;
        PluginManifestPermissions requested;
        _grantIsProvisional = false;
        try
        {
            var db = sp.GetRequiredService<ReeveDbContext>();
            (repositoryId, requested) = await PluginRequestedPermissionsResolver
                .ResolveAsync(db, _pluginTypeId, _requested, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "WASM trigger '{PluginTypeId}': could not resolve the marketplace requested-set; using an empty grant.",
                _pluginTypeId);
            repositoryId = Reeve.Domain.Entities.PluginGrant.BundledRepositoryId;
            requested = PluginManifestPermissions.Empty;
            _grantIsProvisional = true;
        }

        var systemUserId = await systemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);

        return await hostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.SteadyState,
                InstanceId: _instanceId,
                IdIsPluginInstance: false,
                RepositoryId: repositoryId,
                PluginTypeId: _pluginTypeId,
                Requested: requested,
                SystemUserId: systemUserId,
                Logger: _logger,
                DeviceEvents: null,
                IssueRegistry: null,
                BuiltOn: _builtOn),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> ResolveGrantIdentityAsync(
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await PluginRequestedPermissionsResolver.ResolveAsync(
            db, _pluginTypeId, _requested, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyCollection<string> BuildSensitiveConfigKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in _descriptor.ConfigSchema ?? Array.Empty<PluginConfigField>())
        {
            if (field.Sensitive && !string.IsNullOrWhiteSpace(field.Name))
            {
                keys.Add(field.Name);
            }
        }

        return keys;
    }

    private async Task OnDecisionAsync(string responseJson, CancellationToken cancellationToken)
    {
        TriggerDecision? decision;
        try
        {
            decision = JsonSerializer.Deserialize<TriggerDecision>(responseJson, WasmAbi.Json);
        }
        catch (JsonException)
        {
            return;
        }

        if (decision?.Fire == true && _context is not null)
        {
            await _context.FireAsync(null, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _grantSnapshot = null;
        UnsubscribeFromFeed();

        if (_pump is not null)
        {
            await _pump.DisposeAsync().ConfigureAwait(false);
            _pump = null;
        }

        if (_module is { } retiredModule) _runtime.Evict(retiredModule);
        _module = null;
        _context = null;
        await DisposeHostServicesAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _grantSnapshot = null;
        UnsubscribeFromFeed();

        if (_pump is not null)
        {
            await _pump.DisposeAsync().ConfigureAwait(false);
            _pump = null;
        }

        if (_module is { } retiredModule) _runtime.Evict(retiredModule);
        _module = null;
        await DisposeHostServicesAsync().ConfigureAwait(false);
    }

    private void UnsubscribeFromFeed()
    {
        if (_handler is not null)
        {
            _subscribedFeed?.Unsubscribe(_handler);
            _handler = null;
        }

        _subscribedFeed = null;
    }

    private async ValueTask DisposeHostServicesAsync()
    {
        var host = _hostServices;
        _hostServices = null;
        if (host is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record TriggerEvent(string Type, TypedDeviceSnapshot Snapshot);

    private sealed record TriggerDecision(bool Fire);
}
