using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed partial class PluginTypeStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginTypeCatchUp.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var installations = await db.PluginInstallations.ToListAsync(cancellationToken).ConfigureAwait(false);

        var uninstalled = await db.PluginOperations
            .Where(operation => operation.Kind == PluginOperationKind.Uninstall
                && !db.PluginInstallations.Any(installation => installation.PluginTypeId == operation.PluginTypeId))
            .GroupBy(operation => operation.PluginTypeId)
            .Select(ofType => new { TypeId = ofType.Key, UninstalledUtc = ofType.Max(operation => operation.StartedUtc) })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var state = PluginTypeState.Build(
            installations, uninstalled.Select(row => (row.TypeId, row.UninstalledUtc)).ToList(), context.Previous as PluginTypeState);
        var logger = services.GetService<ILogger<PluginTypeStateReconciler>>();
        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
        {
            var installed = state.Types.Values.Count(e => e.IsInstalled);
            var uninstalledCount = state.Types.Values.Count(e => !e.IsInstalled);
            LogPluginTypeStateRead(logger, context.Head, context.PassNumber, context.FullLoad, installed, uninstalledCount);
        }

        return new ReconcileResult(state) { Deferred = (generation, superseded) => services.GetRequiredService<IPluginTypeCatchUp>().RunAsync(PluginConfigView.Of(generation), superseded).AfterAsync(services) };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "plugin_type state read at head {Head} (pass {Pass}, full {Full}): {Installed} installed, {Uninstalled} uninstalled type(s).")]
    private static partial void LogPluginTypeStateRead(ILogger logger, long head, long pass, bool full, int installed, int uninstalled);
}
