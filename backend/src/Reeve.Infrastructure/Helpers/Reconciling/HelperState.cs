using System.Collections.Frozen;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Helpers.Reconciling;

public sealed class HelperState
{
    private HelperState(FrozenDictionary<Guid, HelperRecord> helpers, int dependencyRowCount)
    {
        Helpers = helpers;
        DependencyRowCount = dependencyRowCount;
    }

    internal FrozenDictionary<Guid, HelperRecord> Helpers { get; }
    internal int DependencyRowCount { get; }

    internal static HelperState Load(IReadOnlyList<HelperRow> helpers, IReadOnlyList<(Guid HelperId, string Key)> rows)
    {
        var dependencies = rows.GroupBy(row => row.HelperId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Key).ToFrozenSet(StringComparer.Ordinal));
        return new HelperState(helpers.ToFrozenDictionary(row => row.Id, row => new HelperRecord(
            row.Id, row.Name, row.AttachedDeviceId,
            dependencies.GetValueOrDefault(row.Id) ?? FrozenSet<string>.Empty,
            row.ExpressionBody, row.DebounceMs, row.Type, row.ResultType, row.ConfigJson, row.DisplayName)), rows.Count);
    }
}

internal sealed record HelperRecord(
    Guid Id,
    string Name,
    Guid? AttachedDeviceId,
    FrozenSet<string> DependencyKeys,
    string? ExpressionBody = null,
    int DebounceMs = 0,
    HelperType Type = default,
    string? ResultType = null,
    string ConfigJson = "{}",
    string DisplayName = "");

internal sealed record HelperRow(
    Guid Id,
    string Name,
    Guid? AttachedDeviceId,
    string? ExpressionBody = null,
    int DebounceMs = 0,
    HelperType Type = default,
    string? ResultType = null,
    string ConfigJson = "{}",
    string DisplayName = "");
