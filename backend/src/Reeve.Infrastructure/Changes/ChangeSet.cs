using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

public readonly record struct Change(ChangeKind Kind, Guid? Id = null, bool Removed = false);

public sealed class ChangeSet
{
    private readonly Dictionary<ConfigGroup, HashSet<Type>?> groups = [];
    private readonly HashSet<Change> changes = [];
    private readonly List<Func<Task>> onceCommitted = [];

    public static ChangeSet Of(params ConfigGroup[] groups)
    {
        var set = new ChangeSet();
        foreach (var group in groups)
        {
            set.Add(group, null);
        }

        return set;
    }

    public static ChangeSet Of(params Change[] changes) => new ChangeSet().With(changes);

    public IReadOnlyCollection<ConfigGroup> Groups => groups.Keys;

    public IReadOnlyCollection<Change> Changes => changes;

    public bool IsEmpty => groups.Count == 0 && changes.Count == 0 && onceCommitted.Count == 0;

    internal IReadOnlyList<Func<Task>> OnceCommitted => onceCommitted;

    public IReadOnlySet<Type>? EntitiesOf(ConfigGroup group) => groups[group];

    public ChangeSet With(params Change[] added)
    {
        changes.UnionWith(added);
        return this;
    }

    internal void AddOnceCommitted(IEnumerable<Func<Task>> work) => onceCommitted.AddRange(work);

    internal ChangeSet WithoutProofOfCommit()
    {
        onceCommitted.Clear();
        return this;
    }

    public void Add(Change change) => changes.Add(change);

    public void Add(ConfigGroup group, Type? entity)
    {
        if (!groups.TryGetValue(group, out var entities))
        {
            groups[group] = entity is null ? null : [entity];
        }
        else if (entity is null)
        {
            groups[group] = null;
        }
        else
        {
            entities?.Add(entity);
        }
    }

    public void UnionWith(ChangeSet other)
    {
        foreach (var (group, entities) in other.groups)
        {
            if (entities is null)
            {
                Add(group, null);
                continue;
            }

            foreach (var entity in entities)
            {
                Add(group, entity);
            }
        }

        changes.UnionWith(other.changes);
        onceCommitted.AddRange(other.onceCommitted);
    }

    internal ChangeSet OverriddenBy(ChangeSet? declared)
    {
        var merged = new ChangeSet();
        merged.UnionWith(this);
        if (declared is not null)
        {
            var named = declared.changes.Select(change => change.Kind).ToHashSet();
            merged.changes.RemoveWhere(change => named.Contains(change.Kind));
            merged.UnionWith(declared);
        }

        return merged;
    }
}
