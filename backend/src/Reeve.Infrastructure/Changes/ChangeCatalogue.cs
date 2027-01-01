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
                Added(tracked.Metadata, property => Current(tracked, property), changes);
                break;
            case EntityState.Modified when entries.ContainsKey(tracked.Metadata.ClrType):
                Modified(
                    tracked.Metadata,
                    tracked.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToHashSet(),
                    property => Current(tracked, property),
                    property => Original(tracked, property),
                    changes);
                break;
            case EntityState.Deleted:
                Deleted(tracked.Metadata, property => Original(tracked, property), changes);
                break;
        }
    }

    public void Added(IEntityType entity, Func<string?, IReadOnlyList<Guid?>> current, ChangeSet changes)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups)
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
        ChangeSet changes)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups.Where(rule => rule.Properties.Any(modified.Contains)))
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

    public void Deleted(IEntityType entity, Func<string?, IReadOnlyList<Guid?>> original, ChangeSet changes)
    {
        RowDeleted(entity, original, changes);
        DependentsDeleted(entity, original, changes);
    }

    private void RowDeleted(IEntityType entity, Func<string?, IReadOnlyList<Guid?>> original, ChangeSet changes)
    {
        if (!entries.TryGetValue(entity.ClrType, out var entry))
        {
            return;
        }

        foreach (var rule in entry.Groups)
        {
            changes.Add(rule.Group, entry.Entity);
        }

        foreach (var rule in entry.Kinds.Where(rule => rule.Columns is not ColumnFilter.Insert))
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
        var reach = new Reach();
        foreach (var dependency in DependenciesReachedBy(deleted))
        {
            if (entries.TryGetValue(dependency.Key.DeclaringEntityType.ClrType, out var entry))
            {
                reach.Take(dependency, entry);
            }
        }

        return reach;
    }

    private static IEnumerable<Dependency> DependenciesReachedBy(IEntityType deleted)
    {
        var visited = new HashSet<IEntityType> { deleted };
        var parents = new Queue<IEntityType>([deleted]);
        while (parents.TryDequeue(out var parent))
        {
            foreach (var key in parent.GetReferencingForeignKeys())
            {
                if (key.DeleteBehavior is not (DeleteBehavior.Cascade or DeleteBehavior.SetNull) || ReferencesItsOwnRow(key))
                {
                    continue;
                }

                var cascades = key.DeleteBehavior == DeleteBehavior.Cascade;
                if (cascades && visited.Add(key.DeclaringEntityType))
                {
                    parents.Enqueue(key.DeclaringEntityType);
                }

                yield return new Dependency(key, cascades, HoldsTheDeletedId: parent == deleted);
            }
        }
    }

    private static bool ReferencesItsOwnRow(IForeignKey key) =>
        key.DeclaringEntityType == key.PrincipalEntityType && key.Properties.SequenceEqual(key.PrincipalKey.Properties);

    private sealed record Dependency(IForeignKey Key, bool Cascades, bool HoldsTheDeletedId);

    private sealed class Reach
    {
        private readonly HashSet<(ConfigGroup Group, Type Entity)> groups = [];
        private readonly HashSet<ChangeKind> byDeletedId = [];
        private readonly HashSet<Change> others = [];

        public IReadOnlyCollection<(ConfigGroup Group, Type Entity)> Groups => groups;

        public IReadOnlyCollection<ChangeKind> ByDeletedId => byDeletedId;

        public IReadOnlyCollection<Change> Others => others;

        public void Take(Dependency dependency, CatalogueEntry entry)
        {
            var (key, cascades, holdsTheDeletedId) = dependency;
            var columns = key.Properties.Select(property => property.Name).ToHashSet();
            foreach (var rule in entry.Groups.Where(rule => cascades || rule.Properties.Any(columns.Contains)))
            {
                groups.Add((rule.Group, entry.Entity));
            }

            foreach (var rule in entry.Kinds.Where(rule => cascades || columns.Any(rule.Columns.Counts)))
            {
                if (holdsTheDeletedId && ColumnOf(key.DeclaringEntityType, rule) is { } column && columns.Contains(column))
                {
                    byDeletedId.Add(rule.Kind);
                }
                else if (cascades || rule.Id is not IdSource.Left)
                {
                    others.Add(new Change(rule.Kind, Removed: cascades && rule.Id is IdSource.OwnKey or IdSource.Unnamed));
                }
            }
        }
    }
}
