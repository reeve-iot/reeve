using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginTypeStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginTypeCatchUp.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var installations = await db.PluginInstallations.ToListAsync(cancellationToken).ConfigureAwait(false);

        var uninstalled = await db.PluginUninstallTombstones
            .Where(tombstone => !db.PluginInstallations.Any(installation => installation.PluginTypeId.Trim().ToLower() == tombstone.TypeId))
            .Select(tombstone => new { tombstone.TypeId, tombstone.UninstalledUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var state = PluginTypeState.Build(
            installations, uninstalled.Select(row => (row.TypeId, row.UninstalledUtc)).ToList(), context.Previous as PluginTypeState);
        services.GetService<ILogger<PluginTypeStateReconciler>>()?.LogDebug(
            "plugin_type state read at head {Head} (pass {Pass}, full {Full}): {Installed} installed, {Uninstalled} uninstalled type(s).",
            context.Head, context.PassNumber, context.FullLoad, state.Types.Values.Count(e => e.IsInstalled), state.Types.Values.Count(e => !e.IsInstalled));
        return new ReconcileResult(state) { Deferred = (generation, superseded) => services.GetRequiredService<IPluginTypeCatchUp>().RunAsync(generation, superseded) };
    }
}
