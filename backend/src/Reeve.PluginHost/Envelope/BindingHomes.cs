using System.Collections.Concurrent;

namespace Reeve.PluginHost.Envelope;

internal sealed class BindingHomes
{
    private readonly ConcurrentDictionary<Guid, string> homes = new();

    public void Remember(Guid bindingId, string homeReplicaId) => homes[bindingId] = homeReplicaId;

    public void Forget(Guid bindingId) => homes.TryRemove(bindingId, out _);

    public string? HomeOf(Guid bindingId) => homes.GetValueOrDefault(bindingId);
}
