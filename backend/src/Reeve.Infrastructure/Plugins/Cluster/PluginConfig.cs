namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginConfig(
    long Number,
    PluginInstanceState Instances,
    PluginPoolAssignmentState Assignments,
    PluginTypeState Types,
    PluginGrantState Grants,
    PluginPoolState Pools)
{
    public (string? TypeId, string? DisplayName) AttributionOf(Guid instanceId) =>
        Instances.Rows.TryGetValue(instanceId, out var row) ? (row.PluginTypeId, row.DisplayName) : (null, null);

    public string? PoolOf(Guid instanceId) =>
        Instances.Rows.TryGetValue(instanceId, out var row) ? Assignments.TryPoolOf(row.PluginTypeId) : null;

    public bool HasContentOf(PluginConfig other) =>
        ReferenceEquals(Instances, other.Instances) && ReferenceEquals(Assignments, other.Assignments) && ReferenceEquals(Types, other.Types)
        && ReferenceEquals(Grants, other.Grants) && ReferenceEquals(Pools, other.Pools);
}
