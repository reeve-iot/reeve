using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmPluginFactoryProxy : IPluginFactory
{
    private readonly string _wasmPath;
    private readonly WasmPluginDescriptor _descriptor;
    private readonly PluginManifestPermissions _requested;
    private readonly IWasmRuntime _runtime;

    private readonly WasmPluginKind _kind;

    public WasmPluginFactoryProxy(
        string pluginTypeId,
        string wasmPath,
        WasmPluginDescriptor descriptor,
        PluginManifestPermissions requested,
        IWasmRuntime runtime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(wasmPath);
        PluginTypeId = pluginTypeId;
        _wasmPath = wasmPath;
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _requested = requested ?? throw new ArgumentNullException(nameof(requested));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _kind = descriptor.Kind;
    }

    public string PluginTypeId { get; }

    public string DisplayName => string.IsNullOrWhiteSpace(_descriptor.DisplayName) ? PluginTypeId : _descriptor.DisplayName!;

    public string Description => _descriptor.Description ?? string.Empty;

    public PluginCategory Category =>
        _kind is WasmPluginKind.MqttSubscriber or WasmPluginKind.DeviceDriver
            ? PluginCategory.Input : PluginCategory.Output;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        _descriptor.ConfigSchema ?? Array.Empty<PluginConfigField>();

    public IReadOnlyList<string> RequestedPermissions => _requested.Codes;

    public IReadOnlyList<string> RequestedDeviceTypes => _requested.DeviceTypeNames;

    public IReadOnlyList<string> RequestedHosts => _requested.Hosts;

    private static readonly string[] ReservedBrokerKeys = ["Host", "Port", "Username", "Password", "UseTls"];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var schemaSensitiveNames = ConfigurationSchema.Where(field => field.Sensitive).Select(field => field.Name);
        return Create(instanceId, config, host, schemaSensitiveNames);
    }

    public IReevePlugin Create(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host,
        IEnumerable<string> instanceSensitiveFieldNames)
    {
        ArgumentNullException.ThrowIfNull(host);

        var sensitiveKeys = BuildSensitiveConfigKeys(instanceSensitiveFieldNames);
        var module = _runtime.LoadModule(_wasmPath, new WasmModuleOptions
        {
            HostServices = host,
            InstanceId = instanceId,
            Config = config,
            SensitiveConfigKeys = sensitiveKeys,
        });

        var exposesPeerCall = _descriptor.ExposesPeerCall;
        return _kind switch
        {
            WasmPluginKind.HttpEndpoint => new WasmHttpEndpointProxy(_runtime, module, PluginTypeId, exposesPeerCall),
            WasmPluginKind.MqttSubscriber => new WasmMqttSubscribeProxy(_runtime, module, host, PluginTypeId, config, host.Logger, exposesPeerCall),
            WasmPluginKind.DeviceDriver => new WasmDeviceDriverProxy(_runtime, module, host, PluginTypeId, config, host.Logger, exposesPeerCall),
            _ => new WasmNotificationSinkProxy(_runtime, module, PluginTypeId, exposesPeerCall),
        };
    }

    private IReadOnlyCollection<string> BuildSensitiveConfigKeys(IEnumerable<string> instanceSensitiveFieldNames)
    {
        var keys = new HashSet<string>(ReservedBrokerKeys, StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(instanceSensitiveFieldNames);
        foreach (var field in ConfigurationSchema)
        {
            if (field.Sensitive && !string.IsNullOrWhiteSpace(field.Name))
            {
                keys.Add(field.Name);
            }
        }

        return keys;
    }
}
