using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmNotificationSinkProxy : INotificationSink, IPeerCallHandler
{
    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly string _pluginTypeId;
    private readonly bool _exposesPeerCall;

    private volatile bool _started;
    private volatile bool _disposed;

    public WasmNotificationSinkProxy(IWasmRuntime runtime, IWasmModule module, string pluginTypeId, bool exposesPeerCall = false)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _module = module ?? throw new ArgumentNullException(nameof(module));
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        _pluginTypeId = pluginTypeId;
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
        await _runtime.CallAsync(_module, "describe", string.Empty, cancellationToken).ConfigureAwait(false);
        _started = true;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _started = false;
        return Task.CompletedTask;
    }

    public PluginHealthReport GetHealth() => new(
        _disposed ? PluginHealthStatus.Faulted : _started ? PluginHealthStatus.Healthy : PluginHealthStatus.Unknown,
        _disposed ? "Disposed." : _started ? null : "Not started.",
        DateTimeOffset.UtcNow);

    public async Task SendNotificationAsync(
        string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var input = JsonSerializer.Serialize(
            new NotificationInput(title, message, level, userId?.ToString()), WasmAbi.Json);
        await _runtime.CallAsync(_module, "send", input, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(
        string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var input = JsonSerializer.Serialize(
            new NotificationInput(title, message, level, userId?.ToString()), WasmAbi.Json);

        string outJson;
        try
        {
            outJson = await _runtime.CallAsync(_module, "test", input, cancellationToken).ConfigureAwait(false);
        }
        catch (WasmInvocationException ex)
        {
            return new[] { new NotificationChannelResult(_pluginTypeId, false, ex.Message) };
        }

        try
        {
            var results = JsonSerializer.Deserialize<List<ChannelResultWire>>(outJson, WasmAbi.Json);
            if (results is null)
            {
                return Array.Empty<NotificationChannelResult>();
            }

            return results
                .Select(r => new NotificationChannelResult(r.ChannelName ?? _pluginTypeId, r.Success, r.ErrorMessage))
                .ToList();
        }
        catch (JsonException ex)
        {
            return new[] { new NotificationChannelResult(_pluginTypeId, false, $"malformed test response: {ex.Message}") };
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _runtime.Evict(_module);
        return ValueTask.CompletedTask;
    }

    private sealed record NotificationInput(string Title, string Message, string? Level, string? UserId);
    private sealed record ChannelResultWire(string? ChannelName, bool Success, string? ErrorMessage);
}
