using System.Security.Cryptography;
using System.Text;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record DesiredInputs(
    PluginInstanceState Instances,
    PluginPoolAssignmentState Assignments,
    PluginTypeState Types,
    PluginGrantState Grants)
{
    public IReadOnlySet<Guid> Deleting { get; init; } = new HashSet<Guid>();
}

internal sealed record PoolDesired(DesiredInstances Set, IReadOnlyList<RefusedInstance> Refused, IReadOnlyList<UnreadyInstance> Unready);

internal static class PoolDesiredSets
{
    private sealed record Typed(Guid Id, PluginInstanceRowState Row, PluginTypeEntry? Entry, PooledTypeLoad Load);

    public static async Task<PoolDesired> BuildAsync(string poolId, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var members = inputs.Instances.Rows
            .Where(row => row.Value.IsEnabled && inputs.Assignments.TryPoolOf(row.Value.PluginTypeId) == poolId)
            .Select(row => (Id: row.Key, Row: row.Value, Entry: inputs.Types.Find(row.Value.PluginTypeId)))
            .Select(member => new Typed(member.Id, member.Row, member.Entry, builds.LoadOf(member.Row.PluginTypeId, member.Entry?.InstalledVersion)))
            .OrderBy(member => member.Id)
            .ToList();
        var runnable = new List<Typed>();
        var refused = new List<RefusedInstance>();
        var unready = new List<UnreadyInstance>();
        foreach (var member in members)
        {
            if (inputs.Deleting.Contains(member.Id))
            {
                unready.Add(new UnreadyInstance(member.Id, member.Row.PluginTypeId, "it is being deleted"));
            }
            else if (member.Load is PooledTypeLoad.Refused refusal)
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

        var (instances, unopened) = await InstancesAsync(runnable, inputs, builds, cancellationToken).ConfigureAwait(false);
        return new PoolDesired(
            new DesiredInstances(instances) { Unready = [.. unready.Select(instance => instance.InstanceId).Concat(unopened.Select(instance => instance.InstanceId)).Order()] },
            [.. refused.Concat(unopened).OrderBy(instance => instance.InstanceId)],
            unready);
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
        ({ ArtifactSha256: { } named }, PooledTypeLoad.Loaded { ArtifactSha256: { } held }) when !string.Equals(named, held, StringComparison.OrdinalIgnoreCase) =>
            $"the plugin type '{member.Row.PluginTypeId}' is loaded from another artifact on this replica than the installed one",
        _ => null,
    };

    private static async Task<(IReadOnlyList<DesiredInstance> Instances, IReadOnlyList<RefusedInstance> Unopened)> InstancesAsync(
        List<Typed> members, DesiredInputs inputs, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var desired = new List<DesiredInstance>(members.Count);
        var unopened = new List<RefusedInstance>();
        foreach (var ofType in members.GroupBy(member => member.Row.PluginTypeId, StringComparer.OrdinalIgnoreCase))
        {
            PooledTypeBuild build;
            try
            {
                build = await builds.BuildAsync(ofType.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                unopened.AddRange(ofType.Select(member => new RefusedInstance(
                    member.Id, member.Row.PluginTypeId, $"The files of the plugin type '{ofType.Key}' cannot be opened: {exception.Message}")));
                continue;
            }

            desired.AddRange(ofType.Select(member => new DesiredInstance(
                member.Id,
                new InstanceBuild(
                    member.Row.PluginTypeId,
                    build.AssemblySha256,
                    build.FilesDigest,
                    member.Row.ConfigRevision,
                    build.EntryPath,
                    GrantFingerprintOf(inputs.Grants.KeyState(member.Row.PluginTypeId))))));
        }

        return ([.. desired.OrderBy(instance => instance.InstanceId)], unopened);
    }
}
