using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmMqttSubscribeProxy : IInputPlugin, IPeerCallHandler
{
    private const string TopicsKey = "Topics";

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

    public WasmMqttSubscribeProxy(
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

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            throw new InvalidOperationException("WasmMqttSubscribeProxy is already started.");
        }

        await _runtime.CallAsync(_module, "describe", string.Empty, cancellationToken).ConfigureAwait(false);

        var openMqtt = WasmMqttSessions.Granted(_host, _pluginTypeId)
                       ?? throw new InvalidOperationException(WasmMqttSessions.MissingGrant("mqtt-subscribe", _pluginTypeId));

        var topics = ParseTopics(_config);
        if (topics.Count == 0)
        {
            _logger.LogWarning(
                "WASM mqtt-subscribe '{PluginTypeId}' started with no '{TopicsKey}' configured — nothing to subscribe.",
                _pluginTypeId, TopicsKey);
        }

        var connection = openMqtt(new MqttConnectionOptions(
            Role: $"wasm-sub-{_pluginTypeId}",
            UseTls: ReadBool(_config, "UseTls"),
            Host: ReadString(_config, "Host"),
            Port: ReadInt(_config, "Port"),
            Username: ReadString(_config, "Username"),
            Password: ReadString(_config, "Password")));

        _pump = new WasmEventPump(
            _runtime,
            _module,
            new WasmEventPumpOptions(),
            onError: (ev, ex) => _logger.LogWarning(
                ex, "WASM mqtt-subscribe '{PluginTypeId}' on_event delivery failed for {Event}.", _pluginTypeId, ev));

        _connection = connection;

        foreach (var topic in topics)
        {
            await _connection.SubscribeAsync(
                new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, HandleMessageAsync),
                cancellationToken).ConfigureAwait(false);
        }

        await _connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        _started = true;
    }

    private Task HandleMessageAsync(MqttInboundMessage message, CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            new MqttEvent("mqtt", message.Topic, message.Payload), WasmAbi.Json);
        _pump?.Enqueue(json);
        return Task.CompletedTask;
    }

    public PluginHealthReport GetHealth() => new(
        _disposed ? PluginHealthStatus.Faulted
            : _started && _connection?.IsConnected == true ? PluginHealthStatus.Healthy
            : _started ? PluginHealthStatus.Degraded
            : PluginHealthStatus.Unknown,
        _disposed ? "Disposed." : _started ? null : "Not started.",
        DateTimeOffset.UtcNow);

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        _logger.LogDebug(
            "WASM mqtt-subscribe '{PluginTypeId}' ignored a command for {SourceId} (ingest-only).", _pluginTypeId, deviceSourceId);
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

    private sealed record MqttEvent(string Type, string Topic, string Payload);
}
