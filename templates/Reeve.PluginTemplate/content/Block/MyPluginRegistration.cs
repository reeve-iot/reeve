using ReeveWorkflow.Abstractions;

namespace Acme.MyPlugin;

public sealed class MyPluginRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new MyPluginFactory()];
}
