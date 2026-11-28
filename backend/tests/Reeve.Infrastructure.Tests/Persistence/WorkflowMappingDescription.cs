using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Reeve.Infrastructure.Tests.Persistence;

internal static class WorkflowMappingDescription
{
    internal static readonly string[] Entities =
    [
        "Workflow",
        "WorkflowVersion",
        "WorkflowExecutionLog",
        "WorkflowExecutionLogEntry",
        "WorkflowExecutionStep",
        "WorkflowExecutionState",
        "WorkflowRestartGeneration",
        "WorkflowRestartWaiter",
        "WorkflowSuspension",
        "WorkflowDebugSession",
        "WorkflowDebugSnapshot"
    ];

    internal static string[] Describe(IModel model)
    {
        var lines = new List<string>();

        foreach (var name in Entities.OrderBy(entity => entity, StringComparer.Ordinal))
        {
            var entityType = model.GetEntityTypes()
                .Single(candidate => candidate.ClrType.Name == name);

            lines.Add($"{entityType.GetSchema()}.{entityType.GetTableName()} <- {name}");

            foreach (var column in entityType.GetProperties()
                         .Select(property => property.GetColumnName())
                         .OrderBy(column => column, StringComparer.Ordinal))
            {
                lines.Add($"    column {column}");
            }

            foreach (var constraint in entityType.GetCheckConstraints()
                         .OrderBy(constraint => constraint.Name, StringComparer.Ordinal))
            {
                lines.Add($"    check {constraint.Name} = {constraint.Sql}");
            }
        }

        return [.. lines];
    }

    internal static string[] DescribeKeys(IModel model)
    {
        var lines = new List<string>();

        foreach (var name in Entities.OrderBy(entity => entity, StringComparer.Ordinal))
        {
            var entityType = model.GetEntityTypes()
                .Single(candidate => candidate.ClrType.Name == name);

            var columns = entityType.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName());
            lines.Add($"{name} key ({string.Join(",", columns)})");
        }

        return [.. lines];
    }

    internal static string[] DescribeIndexes(IModel model)
    {
        var lines = new List<string>();

        foreach (var name in Entities.OrderBy(entity => entity, StringComparer.Ordinal))
        {
            var entityType = model.GetEntityTypes()
                .Single(candidate => candidate.ClrType.Name == name);

            foreach (var index in entityType.GetIndexes()
                         .Select(index => new
                         {
                             Columns = string.Join(",", index.Properties.Cast<IReadOnlyProperty>().Select(property => property.GetColumnName())),
                             index.IsUnique,
                             Filter = index.GetFilter()
                         })
                         .OrderBy(index => index.Columns, StringComparer.Ordinal))
            {
                lines.Add($"{name} index ({index.Columns}) unique={index.IsUnique} filter={index.Filter ?? "-"}");
            }
        }

        return [.. lines];
    }
}
