using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Plugins;

public sealed class DeviceIngestViewPending
{
    private readonly ConditionalWeakTable<DbContext, Set> sets = new();

    internal void Add(DbContext context, Guid logicalDeviceId) => Of(context).Devices.Add(logicalDeviceId);

    internal void AddSource(DbContext context, Guid sourceId) => Of(context).Sources.Add(sourceId);

    internal void AddLocal(DbContext context, Guid logicalDeviceId) => Of(context).Local.Add(logicalDeviceId);

    internal void AddReset(DbContext context, Guid logicalDeviceId) => Of(context).Resets.Add(logicalDeviceId);

    internal bool TryTake(
        DbContext context, out Guid[] logicalDeviceIds, out Guid[] sourceIds, out Guid[] localOnlyIds, out Guid[] resetIds)
    {
        if (sets.TryGetValue(context, out var set) && (set.Devices.Count > 0 || set.Sources.Count > 0 || set.Local.Count > 0 || set.Resets.Count > 0))
        {
            logicalDeviceIds = set.Devices.ToArray();
            sourceIds = set.Sources.ToArray();
            localOnlyIds = set.Local.Where(id => !set.Devices.Contains(id)).ToArray();
            resetIds = set.Resets.ToArray();
            set.Devices.Clear();
            set.Sources.Clear();
            set.Local.Clear();
            set.Resets.Clear();
            return true;
        }

        logicalDeviceIds = [];
        sourceIds = [];
        localOnlyIds = [];
        resetIds = [];
        return false;
    }

    private Set Of(DbContext context) => sets.GetValue(context, static _ => new Set());

    private sealed class Set
    {
        public HashSet<Guid> Devices { get; } = [];

        public HashSet<Guid> Sources { get; } = [];

        public HashSet<Guid> Local { get; } = [];

        public HashSet<Guid> Resets { get; } = [];
    }
}
