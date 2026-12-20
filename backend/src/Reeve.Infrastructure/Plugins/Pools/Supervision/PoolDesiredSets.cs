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

internal sealed record RefusedInstance(Guid InstanceId, string PluginTypeId, string Text);

internal abstract record PoolDesired
{
    private PoolDesired()
    {
    }

    public sealed record Ready(DesiredInstances Set, IReadOnlyList<RefusedInstance> Refused) : PoolDesired;

    public sealed record Silent(string Reason) : PoolDesired;
}

internal static class PoolDesiredSets
{
    private sealed record Typed(Guid Id, PluginInstanceRowState Row, PluginTypeEntry? Entry, PooledTypeLoad Load);

    public static async Task<PoolDesired> BuildAsync(string poolId, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var members = inputs.Instances.Rows
            .Where(row => row.Value.IsEnabled && inputs.Assignments.TryPoolOf(row.Value.PluginTypeId) == poolId)
            .Select(row => (Id: row.Key, Row: row.Value, Entry: inputs.Types.Types.GetValueOrDefault(PluginTypeState.Fold(row.Value.PluginTypeId))))
            .Where(member => !PluginTypeState.Uninstalled(member.Entry))
            .Select(member => new Typed(member.Id, member.Row, member.Entry, builds.LoadOf(member.Row.PluginTypeId, member.Entry?.InstalledVersion)))
            .ToList();
        var behind = members
            .Select(member => member.Row.PluginTypeId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(typeId => BehindOf(typeId, members.First(member => string.Equals(member.Row.PluginTypeId, typeId, StringComparison.OrdinalIgnoreCase))))
            .OfType<string>()
            .FirstOrDefault();
        if (behind is not null)
        {
            return new PoolDesired.Silent(behind);
        }

        var runnable = members.Where(member => member.Load is PooledTypeLoad.Loaded).ToList();
        var refused = members
            .Where(member => member.Load is PooledTypeLoad.Refused)
            .Select(member => new RefusedInstance(member.Id, member.Row.PluginTypeId, ((PooledTypeLoad.Refused)member.Load).Text))
            .OrderBy(instance => instance.InstanceId)
            .ToList();
        return new PoolDesired.Ready(new DesiredInstances(inputs.Head, await InstancesAsync(runnable, inputs, builds, cancellationToken).ConfigureAwait(false)), refused);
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

    private static string? BehindOf(string typeId, Typed member) => (member.Entry, member.Load) switch
    {
        (_, PooledTypeLoad.Behind) => $"the plugin type '{typeId}' is not loaded on this replica yet",
        ({ InstalledVersion: { } named }, PooledTypeLoad.Loaded { Version: { } held }) when !string.Equals(named, held, StringComparison.Ordinal) =>
            $"the plugin type '{typeId}' is loaded at version {held} on this replica and the committed generation names version {named}",
        _ => null,
    };

    private static async Task<IReadOnlyList<DesiredInstance>> InstancesAsync(
        List<Typed> members, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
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
