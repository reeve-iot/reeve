using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

public sealed record ChangedGroup(string Group, IReadOnlyList<string>? Entities);

public sealed record ChangedKind(string Kind, IReadOnlyList<Guid>? Ids, bool Removed);

public sealed record ChangeMessage(IReadOnlyList<ChangedGroup> Groups, IReadOnlyList<ChangedKind> Changes)
{
    public static ChangeMessage Of(ChangeSet changes) => new(
        changes.Groups.Select(group => new ChangedGroup(group.ToString(), NamesOf(changes.EntitiesOf(group)))).ToList(),
        changes.Changes
            .GroupBy(change => (change.Kind, change.Removed, Named: change.Id is not null))
            .Select(group => new ChangedKind(
                group.Key.Kind.ToString(),
                group.Key.Named ? group.Select(change => change.Id!.Value).ToList() : null,
                group.Key.Removed))
            .ToList());

    internal ChangeSet Read()
    {
        var changes = new ChangeSet();
        foreach (var group in Groups)
        {
            if (!Enum.TryParse<ConfigGroup>(group.Group, out var known))
            {
                continue;
            }

            var entities = group.Entities?.Select(ChangeCatalogue.Product.EntityNamed).ToList();
            if (entities is null || entities.Contains(null))
            {
                changes.Add(known, null);
                continue;
            }

            foreach (var entity in entities)
            {
                changes.Add(known, entity);
            }
        }

        foreach (var change in Changes)
        {
            if (!Enum.TryParse<ChangeKind>(change.Kind, out var kind))
            {
                continue;
            }

            foreach (var id in change.Ids?.Select(id => (Guid?)id) ?? [null])
            {
                changes.Add(new Change(kind, id, change.Removed));
            }
        }

        return changes;
    }

    private static List<string>? NamesOf(IReadOnlySet<Type>? entities) =>
        entities?.Select(entity => entity.Name).Order(StringComparer.Ordinal).ToList();
}
