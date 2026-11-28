using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed record WasmModuleOptions
{
    public IPluginHostServices? HostServices { get; init; }

    public Guid InstanceId { get; init; }

    public IReadOnlyDictionary<string, string>? Config { get; init; }

    public IReadOnlyCollection<string>? SensitiveConfigKeys { get; init; }

    public int MaxPoolSize { get; init; } = 4;
}
