namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed record WasmSandboxLimits
{
    public static WasmSandboxLimits Default { get; } = new();

    public int MaxMemoryPages { get; init; } = 512;

    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
