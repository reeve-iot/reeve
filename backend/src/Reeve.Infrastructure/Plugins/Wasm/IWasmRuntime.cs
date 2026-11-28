using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public interface IWasmRuntime
{
    IWasmModule LoadModule(string wasmFilePath, WasmModuleOptions options);

    void Evict(IWasmModule module);

    Task<string> CallAsync(IWasmModule module, string exportName, string inputJson, CancellationToken ct);

    Task<WasmPluginDescriptor> DescribeAsync(IWasmModule module, CancellationToken ct);
}
