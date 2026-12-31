using System.Collections.Frozen;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FixedPluginConfig : IConfigView<PluginConfig>
{
    public static PluginConfig Empty { get; } = new(
        1,
        new PluginInstanceState(FrozenDictionary<Guid, PluginInstanceRowState>.Empty),
        new PluginPoolAssignmentState(FrozenDictionary<string, string>.Empty),
        new PluginTypeState(FrozenDictionary<string, PluginTypeEntry>.Empty),
        new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty),
        new PluginPoolState(FrozenDictionary<string, string>.Empty, FrozenDictionary<string, string>.Empty));

    public PluginConfig? Value { get; set; } = Empty;

    public PluginConfig? TryGet() => Value;

    public void Assign(params (string Type, string Pool)[] assignments) =>
        Value = (Value ?? Empty) with { Assignments = new PluginPoolAssignmentState(assignments.ToFrozenDictionary(row => PluginTypeState.Fold(row.Type), row => row.Pool)) };

    public void Hold(params (Guid Id, string Type)[] instances) =>
        Value = (Value ?? Empty) with { Instances = new PluginInstanceState(instances.ToFrozenDictionary(row => row.Id, row => new PluginInstanceRowState(row.Type, true, 1, row.Type))) };

    public void Install(params PluginTypeEntry[] types) =>
        Value = (Value ?? Empty) with { Types = new PluginTypeState(types.ToFrozenDictionary(entry => PluginTypeState.Fold(entry.TypeId))) };

    public void Grant(FrozenDictionary<string, PluginGrantTypeState> grants) =>
        Value = (Value ?? Empty) with { Grants = new PluginGrantState(grants) };
}
