namespace Reeve.Infrastructure.Plugins.Wasm;

internal sealed class WasmBlockModuleSlot : IWasmModule
{
    private IWasmModule? _current;

    public IWasmModule? Current => Volatile.Read(ref _current);

    public string SourcePath => Current?.SourcePath ?? string.Empty;

    public IWasmModule? Swap(IWasmModule next) => Interlocked.Exchange(ref _current, next);

    public IWasmModule? Take() => Interlocked.Exchange(ref _current, null);
}
