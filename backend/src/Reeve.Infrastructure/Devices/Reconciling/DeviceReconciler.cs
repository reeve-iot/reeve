using System.Globalization;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class DeviceReconciler(
    ReconcileDbContextFactory contexts, PluginDeviceOwnershipIndex index, InstalledDeviceState installed,
    DeviceAccessChangeSource changes, MatterBridgeStateSignal matter) : IReconciler
{
    public const string Type = "device";

    private long builds;

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        var build = Interlocked.Increment(ref builds);
        var hinted = HintedDevices(context);
        var previous = context.Previous as DeviceState;

        using var db = contexts.Create(context);
        var state = await LoadStateAsync(hinted, previous, build,
            () => hinted is { Count: 0 } ? Task.FromResult<List<DeviceRow>>([]) : DeviceStateLoader.LoadAsync(db, hinted, cancellationToken));
        return ResultOf(state, previous);
    }

    internal async Task<DeviceState> LoadStateAsync(IReadOnlySet<Guid>? hinted, DeviceState? previous, long build, Func<Task<List<DeviceRow>>> load)
    {
        var threshold = index.Stamp;
        var rows = await load();
        var state = hinted is null
            ? DeviceState.Load(rows, build, threshold)
            : previous!.WithReloaded(hinted, rows, build, threshold);
        return state;
    }

    internal ReconcileResult ResultOf(DeviceState state, DeviceState? previous) => new(state)
    {
        Deferred = (generation, _) =>
        {
            generation.TryActivate(Type, () => Install(state));
            List<Exception> failures = [];
            try
            {
                if (previous is null || !SameIds(previous, state)) changes.Raise();
            }
            catch (Exception exception) { failures.Add(exception); }
            try { matter.Raise(); }
            catch (Exception exception) { failures.Add(exception); }
            if (failures.Count > 0) throw new AggregateException(failures).Flatten();
            return Task.CompletedTask;
        },
    };

    private static bool SameIds(DeviceState previous, DeviceState state) =>
        previous.Devices.Count == state.Devices.Count && state.Devices.Keys.All(previous.Devices.ContainsKey);

    internal void Install(DeviceState state)
    {
        index.ReplaceAll(state.Ownership, state.OverlayThreshold);
        installed.Install(state);
    }

    internal static IReadOnlySet<Guid>? HintedDevices(ReconcileContext context)
    {
        if (context.FullLoad || context.Hints is null || context.Previous is not DeviceState) return null;

        var ids = new HashSet<Guid>();
        foreach (var key in context.Hints)
        {
            if (key.Length == 0) continue;
            if (!Guid.TryParse(key, CultureInfo.InvariantCulture, out var id))
            {
                throw new InvalidOperationException($"device state: hint '{key}' is not a device id");
            }
            ids.Add(id);
        }
        return ids;
    }
}
