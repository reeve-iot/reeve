using System.Globalization;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class DeviceReconciler(
    ReconcileDbContextFactory contexts, DeviceAccessChangeSource changes, MatterBridgeStateSignal matter) : IReconciler
{
    public const string Type = "device";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        var hinted = HintedDevices(context);
        var previous = context.Previous as DeviceState;

        using var db = contexts.Create(context);
        List<DeviceRow> rows = hinted is { Count: 0 } ? [] : await DeviceStateLoader.LoadAsync(db, hinted, cancellationToken);
        return ResultOf(hinted is null ? DeviceState.Load(rows, previous) : previous!.WithReloaded(hinted, rows), previous);
    }

    internal ReconcileResult ResultOf(DeviceState state, DeviceState? previous) => new(state)
    {
        Deferred = (_, _) =>
        {
            List<Exception> failures = [];
            try
            {
                if (previous?.HasSameDevicesAs(state) != true) changes.Raise();
            }
            catch (Exception exception) { failures.Add(exception); }
            try { matter.Raise(); }
            catch (Exception exception) { failures.Add(exception); }
            if (failures.Count > 0) throw new AggregateException(failures).Flatten();
            return Task.CompletedTask;
        },
    };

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
