namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginConfig(
    long Number,
    PluginInstanceState Instances,
    PluginPoolAssignmentState Assignments,
    PluginTypeState Types,
    PluginGrantState Grants,
    PluginPoolState Pools)
{
    public bool HasContentOf(PluginConfig other) =>
        ReferenceEquals(Instances, other.Instances) && ReferenceEquals(Assignments, other.Assignments) && ReferenceEquals(Types, other.Types)
        && ReferenceEquals(Grants, other.Grants) && ReferenceEquals(Pools, other.Pools);
}
