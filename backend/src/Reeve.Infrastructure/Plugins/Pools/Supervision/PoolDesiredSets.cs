using System.Security.Cryptography;
using System.Text;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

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

    public static async Task<PoolDesired> BuildAsync(string poolId, PluginConfig config, IPooledTypeBuilds builds, CancellationToken cancellationToken)
    {
        var members = config.Instances.Rows
            .Where(row => row.Value.IsEnabled && config.Assignments.TryPoolOf(row.Value.PluginTypeId) == poolId)
            .Select(row => (Id: row.Key, Row: row.Value, Entry: config.Types.Find(row.Value.PluginTypeId)))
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
            .ToList();
        var (instances, unopened) = await InstancesAsync(runnable, config, builds, cancellationToken).ConfigureAwait(false);
        return new PoolDesired.Ready(
            new DesiredInstances(config.Number, instances) { Unready = [.. unopened.Select(instance => instance.InstanceId)] },
            [.. refused.Concat(unopened).OrderBy(instance => instance.InstanceId)]);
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
        ({ InstalledVersion: var named }, PooledTypeLoad.Loaded { Version: { } held }) when !string.Equals(named, held, StringComparison.Ordinal) =>
            $"the plugin type '{typeId}' is loaded at version {held} on this replica and the configuration names version {named}",
        ({ ArtifactSha256: { } named }, PooledTypeLoad.Loaded { ArtifactSha256: { } held }) when !string.Equals(named, held, StringComparison.OrdinalIgnoreCase) =>
            $"the plugin type '{typeId}' is loaded from another artifact on this replica than the configuration names",
        _ => null,
    };

    private static async Task<(IReadOnlyList<DesiredInstance> Instances, IReadOnlyList<RefusedInstance> Unopened)> InstancesAsync(
        List<Typed> members, PluginConfig config, IPooledTypeBuilds builds, CancellationToken cancellationToken)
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
                    GrantFingerprintOf(config.Grants.KeyState(member.Row.PluginTypeId))))));
        }

        return ([.. desired.OrderBy(instance => instance.InstanceId)], unopened);
    }
}
