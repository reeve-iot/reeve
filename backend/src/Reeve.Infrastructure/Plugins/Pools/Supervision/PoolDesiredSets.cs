using System.Security.Cryptography;
using System.Text;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record DesiredInputs(
    long Head,
    PluginInstanceState Instances,
    PluginPoolAssignmentState Assignments,
    PluginTypeState Types,
    PluginGrantState Grants)
{
    public static DesiredInputs Of(IGeneration generation) => new(
        generation.Head,
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType),
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType),
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType),
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType));
}

internal abstract record PoolDesired
{
    private PoolDesired()
    {
    }

    public sealed record Ready(DesiredInstances Set) : PoolDesired;

    public sealed record Silent(string Reason) : PoolDesired;
}

internal static class PoolDesiredSets
{
    public static async Task<PoolDesired> BuildAsync(string poolId, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var members = inputs.Instances.Rows
            .Where(row => row.Value.IsEnabled && inputs.Assignments.TryPoolOf(row.Value.PluginTypeId) == poolId)
            .Select(row => (Id: row.Key, Row: row.Value, Entry: inputs.Types.Types.GetValueOrDefault(PluginTypeState.Fold(row.Value.PluginTypeId))))
            .Where(member => !PluginTypeState.Uninstalled(member.Entry))
            .ToList();
        var stale = members
            .Select(member => member.Row.PluginTypeId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(typeId => StalenessOf(typeId, inputs, builds))
            .OfType<string>()
            .FirstOrDefault();
        return stale is not null
            ? new PoolDesired.Silent(stale)
            : new PoolDesired.Ready(new DesiredInstances(inputs.Head, await InstancesAsync(members, inputs, builds, cancellationToken).ConfigureAwait(false)));
    }

    public static string GrantFingerprintOf(PluginGrantTypeState state)
    {
        var text = string.Join(
            ';',
            state.ByRepository
                .OrderBy(pair => pair.Key)
                .Select(pair => $"{pair.Key:N}|{string.Join(',', pair.Value.Codes)}|{string.Join(',', pair.Value.DeviceTypes)}|{string.Join(',', pair.Value.Hosts)}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string? StalenessOf(string typeId, DesiredInputs inputs, IPooledTypeBuilds builds)
    {
        var entry = inputs.Types.Types.GetValueOrDefault(PluginTypeState.Fold(typeId));
        var loaded = builds.Loaded(typeId);
        return (entry, loaded) switch
        {
            (_, null) => $"the plugin type '{typeId}' is not loaded as a pooled type on this replica",
            (null, _) => null,
            ({ InstalledVersion: { } named }, { Version: { } held }) when !string.Equals(named, held, StringComparison.Ordinal) =>
                $"the plugin type '{typeId}' is loaded at version {held} on this replica and the committed generation names version {named}",
            _ => null,
        };
    }

    private static async Task<IReadOnlyList<DesiredInstance>> InstancesAsync(
        List<(Guid Id, PluginInstanceRowState Row, PluginTypeEntry? Entry)> members, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var built = new Dictionary<string, PooledTypeBuild>(StringComparer.OrdinalIgnoreCase);
        var desired = new List<DesiredInstance>(members.Count);
        foreach (var member in members.OrderBy(member => member.Id))
        {
            if (!built.TryGetValue(member.Row.PluginTypeId, out var build))
            {
                built[member.Row.PluginTypeId] = build = await builds.BuildAsync(member.Row.PluginTypeId, cancellationToken).ConfigureAwait(false);
            }

            desired.Add(new DesiredInstance(
                member.Id,
                new InstanceBuild(
                    member.Row.PluginTypeId,
                    build.AssemblySha256,
                    build.FilesDigest,
                    member.Row.ConfigRevision,
                    build.EntryPath,
                    GrantFingerprintOf(inputs.Grants.KeyState(member.Row.PluginTypeId)))));
        }

        return desired;
    }
}
