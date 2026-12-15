using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledBlockHostServices(WorkflowBlockFacadeScope scope, PooledPartsOwner owner, IPluginHostServices facade) : IWorkflowHostServices
{
    public WorkflowBlockFacadeScope Scope => scope;

    public PooledPartsOwner Owner => owner;

    public IPluginHostServices Facade => facade;

    public IReadOnlyCollection<string> GrantedPermissions => facade.GrantedPermissions;

    public T? TryGet<T>()
        where T : class => facade.TryGet<T>();

    public bool Has<T>()
        where T : class => facade.Has<T>();
}

internal sealed record PooledBlockRuntime(IPooledScopes Scopes, PooledBindings Bindings, PooledHandles Handles, PooledBlockForwarding Forwarding, ISystemClock Clock);
