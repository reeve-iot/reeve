using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolSceneControlAccess(Guid instanceId, HostCalls calls) : ISceneControlAccess
{
    private readonly PoolSceneService service = new(instanceId, calls);

    public Task WithSceneServiceAsync(Func<ISceneService, CancellationToken, Task> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action(service, ct);
    }

    public Task<T> WithSceneServiceAsync<T>(Func<ISceneService, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action(service, ct);
    }
}
