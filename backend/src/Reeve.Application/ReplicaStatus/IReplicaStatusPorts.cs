namespace Reeve.Application.ReplicaStatus;

public interface IPluginInstanceNames
{
    Task<IReadOnlyDictionary<Guid, string>> ResolveAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken = default);
}
