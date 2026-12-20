using Reeve.Infrastructure.OrleansStore;

namespace Reeve.Api;

internal static class TestResetTablePolicy
{
    private static readonly (string Schema, string Table)[] PreservedTables =
    [
        ("integration", "data_protection_keys"),
    ];

    public static string ExclusionPredicate { get; } = BuildExclusionPredicate();

    private static string BuildExclusionPredicate()
    {
        var qualifiedNames = PreservedTables.Select(table => $"'{table.Schema}.{table.Table}'");
        return $"format('%I.%I', schemaname, tablename) NOT IN ({string.Join(", ", qualifiedNames)}) AND schemaname NOT IN ('reeve_cluster', '{OrleansDatabaseOptions.SchemaName}')";
    }
}
