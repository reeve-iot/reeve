using System.Collections.Frozen;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginInstanceRowState(string PluginTypeId, bool IsEnabled, long ConfigRevision)
{
    public static readonly PluginInstanceRowState Gone = new(string.Empty, false, -1);
}

public sealed class PluginInstanceState(FrozenDictionary<Guid, PluginInstanceRowState> rows)
{
    public FrozenDictionary<Guid, PluginInstanceRowState> Rows => rows;

    public PluginInstanceRowState KeyState(Guid instanceId) => rows.GetValueOrDefault(instanceId) ?? PluginInstanceRowState.Gone;

    public static PluginInstanceState Build(
        IEnumerable<(Guid Id, string PluginTypeId, bool IsEnabled, long ConfigRevision)> instanceRows, PluginInstanceState? previous)
    {
        var entries = new Dictionary<Guid, PluginInstanceRowState>();
        foreach (var (id, pluginTypeId, isEnabled, configRevision) in instanceRows)
        {
            var built = new PluginInstanceRowState(pluginTypeId.Trim(), isEnabled, configRevision);
            entries[id] = previous is not null && previous.Rows.TryGetValue(id, out var old) && old == built ? old : built;
        }

        return previous is not null && previous.Rows.Count == entries.Count
            && entries.All(entry => ReferenceEquals(previous.Rows.GetValueOrDefault(entry.Key), entry.Value))
            ? previous
            : new PluginInstanceState(entries.ToFrozenDictionary());
    }

    public bool MembershipDiffers(PluginInstanceState? previous) =>
        previous is null || previous.Rows.Count != rows.Count || rows.Keys.Any(id => !previous.Rows.ContainsKey(id));
}
