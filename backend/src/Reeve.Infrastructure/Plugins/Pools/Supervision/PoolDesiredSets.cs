using System.Security.Cryptography;
using System.Text;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record DesiredInputs(
    PluginInstanceState Instances,
    PluginPoolAssignmentState Assignments,
    PluginTypeState Types,
    PluginGrantState Grants);

internal sealed record PoolDesired(DesiredInstances Set, IReadOnlyList<RefusedInstance> Refused, IReadOnlyList<UnreadyInstance> Unready);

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
            .OrderBy(member => member.Id)
            .ToList();
        var runnable = new List<Typed>();
        var refused = new List<RefusedInstance>();
        var unready = new List<UnreadyInstance>();
        foreach (var member in members)
        {
            if (member.Load is PooledTypeLoad.Refused refusal)
            {
                refused.Add(new RefusedInstance(member.Id, member.Row.PluginTypeId, refusal.Text));
            }
            else if (UnreadyReasonOf(member) is { } reason)
            {
                unready.Add(new UnreadyInstance(member.Id, member.Row.PluginTypeId, reason));
            }
            else
            {
                runnable.Add(member);
            }
        }

        var instances = await InstancesAsync(runnable, inputs, builds, cancellationToken).ConfigureAwait(false);
        return new PoolDesired(new DesiredInstances(0, instances) { Unready = [.. unready.Select(instance => instance.InstanceId)] }, refused, unready);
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

    private static string? UnreadyReasonOf(Typed member) => (member.Entry, member.Load) switch
    {
        (_, PooledTypeLoad.Behind) => $"the plugin type '{member.Row.PluginTypeId}' is not loaded on this replica yet",
        ({ InstalledVersion: { } named }, PooledTypeLoad.Loaded { Version: { } held }) when !string.Equals(named, held, StringComparison.Ordinal) =>
            $"the plugin type '{member.Row.PluginTypeId}' is loaded at version {held} on this replica and version {named} is installed",
        _ => null,
    };

    private static async Task<IReadOnlyList<DesiredInstance>> InstancesAsync(
        List<Typed> members, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var built = new Dictionary<string, PooledTypeBuild>(StringComparer.OrdinalIgnoreCase);
        var desired = new List<DesiredInstance>(members.Count);
        foreach (var member in members)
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
