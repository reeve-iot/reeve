using Reeve.Api.Contracts.Changes;

namespace Reeve.Mobile.Core.Abstractions;

public abstract record ChangedObjects
{
    private ChangedObjects()
    {
    }

    public sealed record None : ChangedObjects;

    public sealed record All : ChangedObjects;

    public sealed record Some(IReadOnlyCollection<Guid> Ids) : ChangedObjects;
}

public sealed class ServerChanges
{
    private readonly Dictionary<ChangeKind, HashSet<Guid>?> kinds = [];

    public ServerChanges Add(ChangeKind kind, IReadOnlyCollection<Guid>? ids = null)
    {
        if (!kinds.TryGetValue(kind, out var held))
        {
            kinds[kind] = ids is null ? null : [.. ids];
        }
        else if (ids is null)
        {
            kinds[kind] = null;
        }
        else
        {
            held?.UnionWith(ids);
        }

        return this;
    }

    public ChangedObjects Of(ChangeKind kind) =>
        !kinds.TryGetValue(kind, out var ids) ? new ChangedObjects.None()
        : ids is null ? new ChangedObjects.All()
        : new ChangedObjects.Some(ids);

    public bool Has(ChangeKind kind) => kinds.ContainsKey(kind);

    public bool Concerns(ChangeKind kind, Guid id) => Of(kind) switch
    {
        ChangedObjects.All => true,
        ChangedObjects.Some some => some.Ids.Contains(id),
        _ => false,
    };
}
