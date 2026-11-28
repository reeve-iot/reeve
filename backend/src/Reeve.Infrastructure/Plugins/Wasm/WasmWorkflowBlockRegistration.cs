using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmWorkflowBlockRegistration : IWorkflowBlockRegistration
{
    private readonly IReadOnlyCollection<IWorkflowBlockFactory> _factories;

    public WasmWorkflowBlockRegistration(
        WasmPluginDescriptor descriptor,
        IWasmRuntime runtime,
        IWasmModule module,
        string source)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(module);

        _factories = descriptor.WorkflowBlocks
            .Select(block => (IWorkflowBlockFactory)new WasmWorkflowBlockFactory(block, runtime, module, source))
            .ToList()
            .AsReadOnly();
    }

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => _factories;
}
