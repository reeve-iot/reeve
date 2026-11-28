using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmHttpEndpointProxy : IHttpEndpointPlugin, IPeerCallHandler
{
    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly string _pluginTypeId;
    private readonly bool _exposesPeerCall;

    private volatile bool _started;
    private volatile bool _disposed;

    public WasmHttpEndpointProxy(IWasmRuntime runtime, IWasmModule module, string pluginTypeId, bool exposesPeerCall = false)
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

    public async Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var input = JsonSerializer.Serialize(
            new RequestWire(request.Method, request.Path, request.Query, request.Headers, request.Body),
            WasmAbi.Json);

        string outJson;
        try
        {
            outJson = await _runtime.CallAsync(_module, "handle_request", input, ct).ConfigureAwait(false);
        }
        catch (WasmInvocationException)
        {
            return ServerError();
        }

        try
        {
            var wire = JsonSerializer.Deserialize<ResponseWire>(outJson, WasmAbi.Json);
            if (wire is null)
            {
                return ServerError();
            }

            var status = wire.Status is > 0 ? wire.Status : 200;
            var headers = wire.Headers is { Count: > 0 }
                ? new Dictionary<string, string>(wire.Headers, StringComparer.OrdinalIgnoreCase)
                : EmptyHeaders;
            return new HttpEndpointResponse(status, headers, wire.Body);
        }
        catch (JsonException)
        {
            return ServerError();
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

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders =
        new Dictionary<string, string>();

    private static HttpEndpointResponse ServerError() => new(500, EmptyHeaders, null);

    private sealed record RequestWire(
        string Method, string Path, string? Query,
        IReadOnlyDictionary<string, string> Headers, string? Body);

    private sealed record ResponseWire(int Status, Dictionary<string, string>? Headers, string? Body);
}
