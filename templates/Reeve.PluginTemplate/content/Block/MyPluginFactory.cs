using ReeveWorkflow.Abstractions;

namespace Acme.MyPlugin;

public sealed class MyPluginFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "acme-my-plugin";

    public string DisplayName => "Acme My Plugin";

    public string Description => "Acme Block plugin generated from the Reeve plugin contribution kit.";

    public string Category => "Custom";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => new MyPlugin();
}
