using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal sealed class WasmTriggerPluginFactory : ITriggerPluginFactory
{
    private readonly string _wasmPath;
    private readonly WasmPluginDescriptor _descriptor;
    private readonly IWasmRuntime _runtime;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PluginManifestPermissions _requested;
    private readonly IServiceScopeFactory _scopeFactory;

    public WasmTriggerPluginFactory(
        string triggerTypeId,
        string wasmPath,
        WasmPluginDescriptor descriptor,
        IWasmRuntime runtime,
        ILoggerFactory loggerFactory,
        PluginManifestPermissions requested,
        IServiceScopeFactory scopeFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(triggerTypeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(wasmPath);
        TriggerTypeId = triggerTypeId;
        _wasmPath = wasmPath;
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _requested = requested ?? throw new ArgumentNullException(nameof(requested));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    }

    public string TriggerTypeId { get; }

    public string DisplayName => string.IsNullOrWhiteSpace(_descriptor.DisplayName) ? TriggerTypeId : _descriptor.DisplayName!;

    public string Description => _descriptor.Description ?? string.Empty;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        _descriptor.ConfigSchema ?? Array.Empty<PluginConfigField>();

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        new WasmTriggerProxy(
            _runtime, _wasmPath, _descriptor, config, TriggerTypeId, _requested, _scopeFactory,
            _loggerFactory.CreateLogger($"WasmTrigger:{TriggerTypeId}"));
}
