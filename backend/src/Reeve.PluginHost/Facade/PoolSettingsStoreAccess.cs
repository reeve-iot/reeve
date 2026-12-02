using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolSettingsStoreAccess(Guid instanceId, HostCalls calls) : ISettingsStoreAccess
{
    private readonly PoolSettingsStore store = new(instanceId, calls);

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action(store, ct);
    }

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action(store, ct);
    }
}
