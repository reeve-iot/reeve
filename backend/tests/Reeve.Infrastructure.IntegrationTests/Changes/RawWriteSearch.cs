using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

internal sealed partial class RawWriteSearch
{
    private sealed record WatchedGroup(ConfigGroup Group, Regex? Columns);

    private sealed record AnnouncedKind(ChangeKind Kind, Regex Columns, bool NewRows);

    private static readonly ConditionalWeakTable<IModel, RawWriteSearch> ByModel = [];

    private readonly ILookup<string, WatchedGroup> groups;
    private readonly ILookup<string, AnnouncedKind> kinds;
    private readonly Regex? writes;

    private RawWriteSearch(IModel model)
    {
        var watched = ChangeCatalogue.Product.Entries
            .Where(entry => entry.Groups.Count > 0 || entry.Kinds.Count > 0)
            .Select(entry => (Entry: entry, Entity: model.FindEntityType(entry.Entity)))
            .Where(pair => pair.Entity is not null)
            .Select(pair => (pair.Entry, Entity: pair.Entity!, Table: pair.Entity!.GetSchemaQualifiedTableName()!))
            .ToList();
        groups = watched
            .SelectMany(pair => pair.Entry.Groups.Select(rule =>
                (pair.Table, Rule: new WatchedGroup(rule.Group, ColumnsOf(pair.Entity, rule.Properties)))))
            .ToLookup(pair => pair.Table, pair => pair.Rule, StringComparer.OrdinalIgnoreCase);
        kinds = watched
            .SelectMany(pair => pair.Entry.Kinds.Select(rule => (pair.Table, Rule: new AnnouncedKind(
                rule.Kind,
                ColumnsOf(pair.Entity, pair.Entity.GetProperties().Select(property => property.Name).Where(rule.Columns.Counts).ToList())
                    ?? NoColumn(),
                rule.Columns is ColumnFilter.AllExcept))))
            .ToLookup(pair => pair.Table, pair => pair.Rule, StringComparer.OrdinalIgnoreCase);
        var names = string.Join('|', watched.Select(pair => Regex.Escape(pair.Table)).Distinct());
        writes = names.Length == 0
            ? null
            : new Regex(
                $@"\b(?<verb>update|delete\s+from|insert\s+into)\s+(?:only\s+)?(?<table>{names})\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static RawWriteSearch For(IModel model) => ByModel.GetValue(model, static key => new RawWriteSearch(key));

    public IReadOnlySet<ConfigGroup> GroupsWrittenBy(string sql) =>
        Writes(sql)
            .SelectMany(write => groups[write.Table]
                .Where(rule => write.Deletes || (write.Named is { } named && rule.Columns is { } columns
                    ? columns.IsMatch(named)
                    : !write.Updates))
                .Select(rule => rule.Group))
            .ToHashSet();

    public IReadOnlySet<ChangeKind> KindsWrittenBy(string sql) =>
        Writes(sql)
            .SelectMany(write => kinds[write.Table]
                .Where(rule => write.Deletes
                    || ((write.Updates || rule.NewRows) && write.Named is { } named && rule.Columns.IsMatch(named)))
                .Select(rule => rule.Kind))
            .ToHashSet();

    private IEnumerable<(string Table, bool Updates, bool Deletes, string? Named)> Writes(string sql)
    {
        if (writes is null)
        {
            yield break;
        }

        var text = sql.Replace("\"", string.Empty, StringComparison.Ordinal);
        foreach (Match write in writes.Matches(text))
        {
            var verb = write.Groups["verb"].Value;
            var updates = verb.Equals("update", StringComparison.OrdinalIgnoreCase);
            var deletes = verb.StartsWith("delete", StringComparison.OrdinalIgnoreCase);
            var named = (updates ? Assignments() : InsertedColumns()).Match(text, write.Index + write.Length);
            yield return (write.Groups["table"].Value, updates, deletes, !deletes && named.Success ? named.Value : null);
        }
    }

    private static Regex? ColumnsOf(IEntityType entity, IReadOnlyList<string> properties)
    {
        if (properties.Count == 0)
        {
            return null;
        }

        var columns = properties.Select(property => Regex.Escape(entity.FindProperty(property)!.GetColumnName()));
        return new Regex($@"\b(?:{string.Join('|', columns)})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"\bset\b.*?(?=\bwhere\b|\bfrom\b|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Assignments();

    [GeneratedRegex(@"\G\s*(?:as\s+\w+\s*)?\([^)]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InsertedColumns();

    [GeneratedRegex(@"(?!)")]
    private static partial Regex NoColumn();
}
