using System.Linq.Expressions;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Changes;

internal abstract record IdSource
{
    private IdSource()
    {
    }

    public sealed record OwnKey : IdSource;

    public sealed record Owner(string Property) : IdSource
    {
        public override string? Column => Property;
    }

    public sealed record Left(string Property) : IdSource
    {
        public override string? Column => Property;
    }

    public sealed record Unnamed : IdSource;

    public virtual string? Column => null;
}

internal abstract record ColumnFilter(IReadOnlySet<string> Properties)
{
    public sealed record AllExcept(IReadOnlySet<string> Properties) : ColumnFilter(Properties)
    {
        public override bool Counts(string property) => !Properties.Contains(property);
    }

    public sealed record Only(IReadOnlySet<string> Properties) : ColumnFilter(Properties)
    {
        public override bool Counts(string property) => Properties.Contains(property);
    }

    public sealed record UpdateOnly(IReadOnlySet<string> Properties) : ColumnFilter(Properties)
    {
        public override bool Counts(string property) => Properties.Contains(property);
    }

    public sealed record Insert() : ColumnFilter(new HashSet<string>())
    {
        public override bool Counts(string property) => false;
    }

    public abstract bool Counts(string property);
}

internal sealed record RowValue(string Column, string Value);

internal sealed record GroupRule(ConfigGroup Group, IReadOnlyList<string> Properties, RowValue? Rows = null);

internal sealed record KindRule(ChangeKind Kind, IdSource Id, ColumnFilter Columns);

internal sealed record CatalogueEntry(Type Entity, IReadOnlyList<GroupRule> Groups, IReadOnlyList<KindRule> Kinds);

internal sealed class EntryOf<TEntity>
    where TEntity : class
{
    private readonly List<GroupRule> groups = [];
    private readonly List<KindRule> kinds = [];

    public static implicit operator CatalogueEntry(EntryOf<TEntity> entry) =>
        new(typeof(TEntity), entry.groups, entry.kinds);

    public EntryOf<TEntity> Group(ConfigGroup group, params Expression<Func<TEntity, object?>>[] properties)
    {
        groups.Add(new GroupRule(group, [.. properties.Select(NameOf)]));
        return this;
    }

    public EntryOf<TEntity> GroupOfRows(
        ConfigGroup group, Expression<Func<TEntity, object?>> column, string value, params Expression<Func<TEntity, object?>>[] properties)
    {
        groups.Add(new GroupRule(group, [.. properties.Select(NameOf)], new RowValue(NameOf(column), value)));
        return this;
    }

    public EntryOf<TEntity> Own(ChangeKind kind, params Expression<Func<TEntity, object?>>[] runtime) =>
        Kind(kind, new IdSource.OwnKey(), Except(runtime));

    public EntryOf<TEntity> Owner(
        ChangeKind kind, Expression<Func<TEntity, object?>> owner, params Expression<Func<TEntity, object?>>[] runtime) =>
        Kind(kind, new IdSource.Owner(NameOf(owner)), Except(runtime));

    public EntryOf<TEntity> Unnamed(ChangeKind kind, params Expression<Func<TEntity, object?>>[] runtime) =>
        Kind(kind, new IdSource.Unnamed(), Except(runtime));

    public EntryOf<TEntity> WhenAdded(ChangeKind kind) => Kind(kind, new IdSource.OwnKey(), new ColumnFilter.Insert());

    public EntryOf<TEntity> WhenRemoved(ChangeKind kind) =>
        Kind(kind, new IdSource.OwnKey(), new ColumnFilter.Only(new HashSet<string>()));

    public EntryOf<TEntity> WhenChanged(ChangeKind kind, params Expression<Func<TEntity, object?>>[] columns) =>
        Kind(kind, new IdSource.OwnKey(), new ColumnFilter.Only(columns.Select(NameOf).ToHashSet()));

    public EntryOf<TEntity> WhenUpdated(ChangeKind kind, params Expression<Func<TEntity, object?>>[] columns) =>
        Kind(kind, new IdSource.OwnKey(), UpdatesOf(columns));

    public EntryOf<TEntity> OwnerWhenUpdated(
        ChangeKind kind, Expression<Func<TEntity, object?>> owner, params Expression<Func<TEntity, object?>>[] columns) =>
        Kind(kind, new IdSource.Owner(NameOf(owner)), UpdatesOf(columns));

    public EntryOf<TEntity> WhenLeft(ChangeKind kind, Expression<Func<TEntity, object?>> owner) =>
        Kind(kind, new IdSource.Left(NameOf(owner)), new ColumnFilter.Only(new HashSet<string> { NameOf(owner) }));

    private EntryOf<TEntity> Kind(ChangeKind kind, IdSource id, ColumnFilter columns)
    {
        kinds.Add(new KindRule(kind, id, columns));
        return this;
    }

    private static ColumnFilter.UpdateOnly UpdatesOf(Expression<Func<TEntity, object?>>[] columns) =>
        new(columns.Select(NameOf).ToHashSet());

    private static ColumnFilter.AllExcept Except(Expression<Func<TEntity, object?>>[] runtime) =>
        new(runtime.Select(NameOf).ToHashSet());

    private static string NameOf(Expression<Func<TEntity, object?>> property) =>
        ((MemberExpression)(property.Body is UnaryExpression boxed ? boxed.Operand : property.Body)).Member.Name;
}
