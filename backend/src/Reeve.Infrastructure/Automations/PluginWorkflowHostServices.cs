using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

internal sealed class PluginWorkflowHostServices(IPluginHostServices inner) : IWorkflowHostServices
{
    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public T? TryGet<T>() where T : class => inner.TryGet<T>();

    public bool Has<T>() where T : class => inner.Has<T>();
}
