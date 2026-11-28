using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmWorkflowBlockFactory : IWorkflowBlockFactory
{
    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly WasmBlockDescriptor _descriptor;

    public WasmWorkflowBlockFactory(WasmBlockDescriptor descriptor, IWasmRuntime runtime, IWasmModule module, string source)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _module = module ?? throw new ArgumentNullException(nameof(module));
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        Source = source;
    }

    public string Source { get; }

    public string BlockTypeId => _descriptor.BlockTypeId;

    public string DisplayName => _descriptor.DisplayName;

    public string Description => _descriptor.Description ?? string.Empty;

    public string Category => _descriptor.Category ?? string.Empty;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => _descriptor.Inputs;

    public IReadOnlyCollection<BlockPortDefinition> Outputs => _descriptor.Outputs;

    public bool HasDynamicPorts => false;

    public bool IsIdempotent => _descriptor.IsIdempotent;

    public IWorkflowBlockPlugin Create() =>
        new WasmWorkflowBlockPlugin(_runtime, _module, _descriptor.BlockTypeId);
}
