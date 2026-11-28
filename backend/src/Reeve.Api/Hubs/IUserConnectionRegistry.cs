using System.Collections.Immutable;

namespace Reeve.Api.Hubs;

public interface IUserConnectionRegistry
{
    void Add(Guid userId, string connectionId);

    void Remove(Guid userId, string connectionId);

    ImmutableHashSet<string> GetConnections(Guid userId);

    int UserCount { get; }
}
