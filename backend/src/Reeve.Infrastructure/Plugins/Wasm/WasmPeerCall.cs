using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal static class WasmPeerCall
{
    public const string ExportName = "handle_peer_call";

    public static async Task<string> InvokeAsync(
        IWasmRuntime runtime, IWasmModule module, PeerCallContext caller, string payload, CancellationToken ct)
    {
        var input = JsonSerializer.Serialize(
            new PeerCallInputWire(caller.CallerPluginTypeId, caller.CallerInstanceId.ToString(), payload),
            WasmAbi.Json);
        return await runtime.CallAsync(module, ExportName, input, ct).ConfigureAwait(false);
    }

    private sealed record PeerCallInputWire(string CallerPluginTypeId, string CallerInstanceId, string Payload);
}
