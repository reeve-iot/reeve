using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Tests.Shared;

internal static class StoredViews
{
    public static IConfigView<DeviceState> Devices(ReeveDbContext db) =>
        new Stored<DeviceState>(() => DeviceState.Load(
            DeviceStateLoader.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult()));

    public static HeldObjects HeldObjects(ReeveDbContext db, WorkflowDbContext? workflowDb = null) =>
        new(
            Devices(db),
            new Stored<HelperState>(() =>
            {
                var rows = HelperStateLoader.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult();
                return HelperState.Load(rows.Helpers, rows.Dependencies);
            }),
            new Stored<GeofenceState>(() => new GeofenceState(
                GeofencesConfigGroup.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult())),
            new Stored<WorkflowDefinitionState>(() => WorkflowDefinitionState.Build(
                WorkflowDefinitionStateLoader.Rows(workflowDb!.Workflows).ToList(), [])));

    private sealed class Stored<TState>(Func<TState> load) : IConfigView<TState>
        where TState : class
    {
        public TState TryGet() => load();
    }
}
