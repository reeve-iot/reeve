using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Reeve.Api.Hubs;

public sealed class UserConnectionRegistry : IUserConnectionRegistry
{
    private readonly ConcurrentDictionary<Guid, ImmutableHashSet<string>> connectionsByUser = new();

    public int UserCount => connectionsByUser.Count;

    public void Add(Guid userId, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(connectionId);

        connectionsByUser.AddOrUpdate(
            userId,
            addValueFactory: static (_, cid) => ImmutableHashSet.Create(StringComparer.Ordinal, cid),
            updateValueFactory: static (_, existing, cid) => existing.Add(cid),
            factoryArgument: connectionId);
    }

    public void Remove(Guid userId, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(connectionId);

        while (connectionsByUser.TryGetValue(userId, out var existing))
        {
            var reduced = existing.Remove(connectionId);
            if (reduced.IsEmpty)
            {
                var kvp = new KeyValuePair<Guid, ImmutableHashSet<string>>(userId, existing);
                if (((ICollection<KeyValuePair<Guid, ImmutableHashSet<string>>>)connectionsByUser).Remove(kvp))
                {
                    return;
                }
            }
            else if (connectionsByUser.TryUpdate(userId, reduced, existing))
            {
                return;
            }
        }
    }

    public ImmutableHashSet<string> GetConnections(Guid userId)
    {
        return connectionsByUser.TryGetValue(userId, out var set)
            ? set
            : ImmutableHashSet<string>.Empty;
    }
}
