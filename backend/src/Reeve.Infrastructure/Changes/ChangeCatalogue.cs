using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

internal sealed partial class ChangeCatalogue
{
    private static readonly IReadOnlyList<Guid?> Unknown = [null];

    private readonly Dictionary<Type, CatalogueEntry> entries;
    private readonly ILookup<string, Type> names;
    private readonly ConditionalWeakTable<IEntityType, Reach> reaches = [];

    public ChangeCatalogue(IEnumerable<CatalogueEntry> entries)
    {
        this.entries = entries.ToDictionary(entry => entry.Entity);
        names = this.entries.Keys.ToLookup(entity => entity.Name);
    }

    public static ChangeCatalogue Product { get; } = new(ProductEntries());

    public IReadOnlyCollection<CatalogueEntry> Entries => entries.Values;

    public CatalogueEntry? Find(Type entity) => entries.GetValueOrDefault(entity);

    public Type? EntityNamed(string name) => names[name].SingleOrDefault();

    public void Collect(EntityEntry tracked, ChangeSet changes)
    {
        switch (tracked.State)
        {
            case EntityState.Added:
                Added(tracked.Metadata, property => Current(tracked, property), changes, column => [tracked.Property(column).CurrentValue]);
                break;
            case EntityState.Modified when entries.ContainsKey(tracked.Metadata.ClrType):
                Modified(
                    tracked.Metadata,
                    tracked.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToHashSet(),
                    property => Current(tracked, property),
                    property => Original(tracked, property),
                    changes,
                    column => [tracked.Property(column).CurrentValue, tracked.Property(column).OriginalValue]);
                break;
            case EntityState.Deleted:
                Deleted(tracked.Metadata, property => Original(tracked, property), changes, column => [tracked.Property(column).OriginalValue]);
                break;
        }
    }

    public void Added(
        IEntityType entity, Func<string?, IReadOnlyList<Guid?>> current, ChangeSet changes,
        Func<string, IReadOnlyList<object?>>? row = null)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups.Where(rule => Reads(rule, row)))
        {
            changes.Add(rule.Group, entry.Entity);
        }

        foreach (var rule in entry.Kinds.Where(rule => rule.Columns is ColumnFilter.AllExcept or ColumnFilter.Insert))
        {
            Name(changes, rule, current(ColumnOf(entity, rule)), removed: false);
        }
    }

    public void Modified(
        IEntityType entity,
        IReadOnlySet<string> modified,
        Func<string?, IReadOnlyList<Guid?>> current,
        Func<string?, IReadOnlyList<Guid?>> original,
        ChangeSet changes,
        Func<string, IReadOnlyList<object?>>? row = null)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups.Where(rule => rule.Properties.Any(modified.Contains) && Reads(rule, row)))
        {
            changes.Add(rule.Group, entry.Entity);
        }

        foreach (var rule in entry.Kinds.Where(rule => modified.Any(rule.Columns.Counts)))
        {
            var column = ColumnOf(entity, rule);
            IReadOnlyList<Guid?> ids = rule.Id switch
            {
                IdSource.Owner => current(column).Union(original(column)).ToList(),
                IdSource.Left => Departed(original(column), current(column)),
                _ => current(column),
            };
            Name(changes, rule, ids, removed: false);
        }
    }

    public void Deleted(
        IEntityType entity, Func<string?, IReadOnlyList<Guid?>> original, ChangeSet changes,
        Func<string, IReadOnlyList<object?>>? row = null)
    {
        RowDeleted(entity, original, changes, row);
        DependentsDeleted(entity, original, changes);
    }

    private void RowDeleted(
        IEntityType entity, Func<string?, IReadOnlyList<Guid?>> original, ChangeSet changes,
        Func<string, IReadOnlyList<object?>>? row)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups.Where(rule => Reads(rule, row)))
        {
            changes.Add(rule.Group, entry.Entity);
        }

        foreach (var rule in entry.Kinds.Where(rule => rule.Columns is not (ColumnFilter.Insert or ColumnFilter.UpdateOnly)))
        {
            Name(changes, rule, original(ColumnOf(entity, rule)), removed: rule.Id is IdSource.OwnKey or IdSource.Unnamed);
        }
    }

    private void DependentsDeleted(IEntityType entity, Func<string?, IReadOnlyList<Guid?>> original, ChangeSet changes)
    {
        var reach = reaches.GetValue(entity, ReachOf);
        foreach (var (group, dependent) in reach.Groups)
        {
            changes.Add(group, dependent);
        }

        var deleted = reach.ByDeletedId.Count > 0 ? original(KeyOf(entity)) : Unknown;
        foreach (var kind in reach.ByDeletedId)
        {
            foreach (var id in deleted)
            {
                changes.Add(new Change(kind, id, Removed: true));
            }
        }

        foreach (var change in reach.Others)
        {
            changes.Add(change);
        }
    }

    public static IReadOnlyList<Guid?> Ids(IReadOnlyPropertyBase property, object? value) => value switch
    {
        Guid id when id != Guid.Empty => [id],
        Guid or null when property.ClrType == typeof(Guid) || property.ClrType == typeof(Guid?) => [],
        _ => Unknown,
    };

    private static bool Reads(GroupRule rule, Func<string, IReadOnlyList<object?>>? row) =>
        rule.Rows is not { } rows || row is null || row(rows.Column).Contains(rows.Value);

    private static void Name(ChangeSet changes, KindRule rule, IReadOnlyList<Guid?> ids, bool removed)
    {
        foreach (var id in ids)
        {
            changes.Add(new Change(rule.Kind, rule.Id is IdSource.Unnamed ? null : id, removed));
        }
    }

    private static IReadOnlyList<Guid?> Departed(IReadOnlyList<Guid?> original, IReadOnlyList<Guid?> current) =>
        original is [null] ? original : original.Except(current).ToList();

    private static string? KeyOf(IEntityType entity) =>
        entity.FindPrimaryKey() is { Properties: [var key] } ? key.Name : null;

    private static string? ColumnOf(IEntityType entity, KindRule rule) => rule.Id switch
    {
        IdSource.OwnKey => KeyOf(entity),
        IdSource.Unnamed => null,
        _ => rule.Id.Column,
    };

    private static IReadOnlyList<Guid?> Current(EntityEntry tracked, string? property) =>
        property is null ? Unknown : Ids(tracked.Property(property).Metadata, tracked.Property(property).CurrentValue);

    private static IReadOnlyList<Guid?> Original(EntityEntry tracked, string? property) =>
        property is null ? Unknown : Ids(tracked.Property(property).Metadata, tracked.Property(property).OriginalValue);

    private Reach ReachOf(IEntityType deleted)
    {
        var groups = new HashSet<(ConfigGroup, Type)>();
        var byDeletedId = new HashSet<ChangeKind>();
        var others = new HashSet<Change>();
        foreach (var reached in KeysReachedFrom(deleted))
        {
            if (!entries.TryGetValue(reached.Key.DeclaringEntityType.ClrType, out var entry))
            {
                continue;
            }

            groups.UnionWith(entry.Groups.Where(rule => reached.Changes(rule.Properties.Contains)).Select(rule => (rule.Group, entry.Entity)));
            foreach (var rule in entry.Kinds)
            {
                switch (Announced(rule, reached, deleted))
                {
                    case Announcement.ByDeletedId:
                        byDeletedId.Add(rule.Kind);
                        break;
                    case Announcement.WithoutId without:
                        others.Add(new Change(rule.Kind, Removed: without.Removed));
                        break;
                }
            }
        }

        return new Reach(groups, byDeletedId, others);
    }

    private static IEnumerable<ReachedKey> KeysReachedFrom(IEntityType deleted)
    {
        var visited = new HashSet<IEntityType> { deleted };
        var parents = new Queue<IEntityType>([deleted]);
        while (parents.TryDequeue(out var parent))
        {
            foreach (var key in parent.GetReferencingForeignKeys().Where(ChangesDependents))
            {
                var reached = new ReachedKey(key, parent, key.DeleteBehavior == DeleteBehavior.Cascade);
                if (reached.Cascades && visited.Add(key.DeclaringEntityType))
                {
                    parents.Enqueue(key.DeclaringEntityType);
                }

                yield return reached;
            }
        }
    }

    private static Announcement Announced(KindRule rule, ReachedKey reached, IEntityType deleted)
    {
        if (!reached.Changes(rule.Columns.Counts) || (reached.Cascades && rule.Columns is ColumnFilter.UpdateOnly))
        {
            return new Announcement.Nothing();
        }

        if (reached.Parent == deleted && ColumnOf(reached.Key.DeclaringEntityType, rule) is { } column && reached.Holds(column))
        {
            return new Announcement.ByDeletedId();
        }

        return rule.Id switch
        {
            IdSource.Left when !reached.Cascades => new Announcement.Nothing(),
            IdSource.OwnKey or IdSource.Unnamed => new Announcement.WithoutId(Removed: reached.Cascades),
            _ => new Announcement.WithoutId(Removed: false),
        };
    }

    private static bool ChangesDependents(IForeignKey key) =>
        key.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull && !ReferencesItsOwnRow(key);

    private static bool ReferencesItsOwnRow(IForeignKey key) =>
        key.DeclaringEntityType == key.PrincipalEntityType && key.Properties.SequenceEqual(key.PrincipalKey.Properties);

    private sealed record ReachedKey(IForeignKey Key, IEntityType Parent, bool Cascades)
    {
        public bool Holds(string column) => Key.Properties.Any(property => property.Name == column);

        public bool Changes(Func<string, bool> counts) => Cascades || Key.Properties.Any(property => counts(property.Name));
    }

    private abstract record Announcement
    {
        private Announcement()
        {
        }

        public sealed record ByDeletedId : Announcement;

        public sealed record WithoutId(bool Removed) : Announcement;

        public sealed record Nothing : Announcement;
    }

    private sealed record Reach(
        IReadOnlyCollection<(ConfigGroup Group, Type Entity)> Groups,
        IReadOnlyCollection<ChangeKind> ByDeletedId,
        IReadOnlyCollection<Change> Others);
}
