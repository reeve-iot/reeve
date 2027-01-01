using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

internal sealed partial class RawWriteSearch
{
    private sealed record WatchedTable(ConfigGroup Group, Regex? Columns);

    private static readonly ConditionalWeakTable<IModel, RawWriteSearch> ByModel = [];

    private readonly ILookup<string, WatchedTable> tables;
    private readonly Regex writes;

    private RawWriteSearch(IModel model)
    {
        tables = ConfigTables.Entities
            .Select(watched => (Watched: watched, Entity: model.FindEntityType(watched.Entity)))
            .Where(pair => pair.Entity is not null)
            .ToLookup(
                pair => pair.Entity!.GetSchemaQualifiedTableName()!,
                pair => new WatchedTable(pair.Watched.Group, ColumnsOf(pair.Entity!, pair.Watched.Properties)),
                StringComparer.OrdinalIgnoreCase);
        var names = string.Join('|', tables.Select(table => Regex.Escape(table.Key)));
        writes = new Regex(
            $@"\b(?<verb>update|delete\s+from|insert\s+into)\s+(?:only\s+)?(?<table>{names})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static RawWriteSearch For(IModel model) => ByModel.GetValue(model, static key => new RawWriteSearch(key));

    public IReadOnlySet<ConfigGroup> GroupsWrittenBy(string sql)
    {
        var groups = new HashSet<ConfigGroup>();
        if (tables.Count == 0)
        {
            return groups;
        }

        var text = sql.Replace("\"", string.Empty, StringComparison.Ordinal);
        foreach (Match write in writes.Matches(text))
        {
            var updates = write.Groups["verb"].ValueSpan.Equals("update", StringComparison.OrdinalIgnoreCase);
            var named = (updates ? Assignments() : InsertedColumns()).Match(text, write.Index + write.Length);
            groups.UnionWith(tables[write.Groups["table"].Value]
                .Where(table => named.Success && table.Columns is { } columns ? columns.IsMatch(named.Value) : !updates)
                .Select(table => table.Group));
        }

        return groups;
    }

    private static Regex? ColumnsOf(IEntityType entity, string[] properties)
    {
        if (properties.Length == 0)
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
}
