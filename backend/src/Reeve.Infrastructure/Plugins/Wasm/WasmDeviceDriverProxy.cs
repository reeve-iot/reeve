using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmDeviceDriverProxy : IInputPlugin, IPeerCallHandler
{
    private const string TopicsKey = "Topics";
    private const string ExecuteExport = "execute";
    private const string OnEventExport = "on_event";

    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly IPluginHostServices _host;
    private readonly string _pluginTypeId;
    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly ILogger _logger;

    private WasmEventPump? _pump;
    private IMqttConnection? _connection;
    private volatile bool _started;
    private volatile bool _disposed;

    private readonly bool _exposesPeerCall;

    public WasmDeviceDriverProxy(
        IWasmRuntime runtime,
        IWasmModule module,
        IPluginHostServices host,
        string pluginTypeId,
        IReadOnlyDictionary<string, string> config,
        ILogger logger,
        bool exposesPeerCall = false)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        _pluginTypeId = pluginTypeId;
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _exposesPeerCall = exposesPeerCall;
    }

    public bool ExposesPeerCalls => _exposesPeerCall;

    public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WasmPeerCall.InvokeAsync(_runtime, _module, caller, payload, ct);
    }

    public bool SupportsTypedCommands => true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            throw new InvalidOperationException("WasmDeviceDriverProxy is already started.");
        }

        await _runtime.CallAsync(_module, "describe", string.Empty, cancellationToken).ConfigureAwait(false);

        var openMqtt = WasmMqttSessions.Granted(_host, _pluginTypeId)
                       ?? throw new InvalidOperationException(WasmMqttSessions.MissingGrant("device-driver", _pluginTypeId));

        var topics = ParseTopics(_config);
        if (topics.Count == 0)
        {
            _logger.LogWarning(
                "WASM device-driver '{PluginTypeId}' started with no '{TopicsKey}' configured — it will receive no inbound messages.",
                _pluginTypeId, TopicsKey);
        }

        _pump = new WasmEventPump(
            _runtime,
            _module,
            new WasmEventPumpOptions(),
            onError: (ev, ex) => _logger.LogWarning(
                ex, "WASM device-driver '{PluginTypeId}' on_event delivery failed for {Event}.", _pluginTypeId, ev));

        try
        {
            _connection = openMqtt(new MqttConnectionOptions(
                Role: $"wasm-driver-{_pluginTypeId}",
                UseTls: ReadBool(_config, "UseTls"),
                Host: ReadString(_config, "Host"),
                Port: ReadInt(_config, "Port"),
                Username: ReadString(_config, "Username"),
                Password: ReadString(_config, "Password")));

            foreach (var topic in topics)
            {
                await _connection.SubscribeAsync(
                    new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, HandleMessageAsync),
                    cancellationToken).ConfigureAwait(false);
            }

            await _connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackPartialStartAsync().ConfigureAwait(false);
            throw;
        }

        _started = true;
    }

    private async ValueTask RollbackPartialStartAsync()
    {
        if (_connection is not null)
        {
            try { await _connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "WASM device-driver '{PluginTypeId}' failed to dispose the connection during Start rollback.",
                    _pluginTypeId);
            }

            _connection = null;
        }

        if (_pump is not null)
        {
            try { await _pump.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "WASM device-driver '{PluginTypeId}' failed to dispose the event pump during Start rollback.",
                    _pluginTypeId);
            }

            _pump = null;
        }
    }

    private Task HandleMessageAsync(MqttInboundMessage message, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(
            new DriverEvent("mqtt", message.Topic, message.Payload), WasmAbi.Json);
        if (_pump?.Enqueue(json) == false)
        {
            _logger.LogWarning(
                "WASM device-driver '{PluginTypeId}' dropped an inbound message (pump full, {Dropped} dropped total).",
                _pluginTypeId, _pump.DroppedCount);
        }

        return Task.CompletedTask;
    }

    public PluginHealthReport GetHealth() => new(
        _disposed ? PluginHealthStatus.Faulted
            : _started && _connection?.IsConnected == true ? PluginHealthStatus.Healthy
            : _started ? PluginHealthStatus.Degraded
            : PluginHealthStatus.Unknown,
        _disposed ? "Disposed." : _started ? null : "Not started.",
        DateTimeOffset.UtcNow);

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        var pump = _pump;
        if (pump is not null &&
            !pump.Enqueue(JsonSerializer.Serialize(new DriverEvent("resync", null, null), WasmAbi.Json)))
        {
            _logger.LogWarning(
                "WASM device-driver '{PluginTypeId}' dropped a resync request (pump full or not started, {Dropped} dropped total).",
                _pluginTypeId, pump.DroppedCount);
        }

        return Task.CompletedTask;
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceSourceId);
        ArgumentNullException.ThrowIfNull(command);

        var json = JsonSerializer.Serialize(
            new DriverCommand(deviceSourceId, command.DeviceType, command.Values), WasmAbi.Json);
        await _runtime.CallAsync(_module, ExecuteExport, json, cancellationToken).ConfigureAwait(false);
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        _logger.LogDebug(
            "WASM device-driver '{PluginTypeId}' ignored the raw command '{Command}' for {SourceId} " +
            "(a driver takes typed commands only).",
            _pluginTypeId, commandName, deviceSourceId);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _started = false;
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        if (_pump is not null)
        {
            await _pump.DisposeAsync().ConfigureAwait(false);
            _pump = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        try
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }

            if (_pump is not null)
            {
                await _pump.DisposeAsync().ConfigureAwait(false);
                _pump = null;
            }
        }
        finally
        {
            _runtime.Evict(_module);
        }
    }

    private static IReadOnlyList<string> ParseTopics(IReadOnlyDictionary<string, string> config)
    {
        if (!config.TryGetValue(TopicsKey, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        return raw
            .Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string? ReadString(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    private static int? ReadInt(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : null;

    private static bool ReadBool(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var v) && bool.TryParse(v, out var b) && b;

    private sealed record DriverEvent(string Type, string? Topic, string? Payload);

    private sealed record DriverCommand(string DeviceSourceId, DeviceType DeviceType, IReadOnlyList<DeviceCommandValue> Values);
}
