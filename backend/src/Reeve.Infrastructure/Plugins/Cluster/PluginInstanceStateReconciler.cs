using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginInstanceStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public const string Type = PluginInstanceConvergence.AggregateType;

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var rows = await db.PluginInstances
            .Select(instance => new { instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return ResultOf(PluginInstanceState.Build(
            rows.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision)), context.Previous as PluginInstanceState));
    }

    internal ReconcileResult ResultOf(PluginInstanceState state) => new(state)
    {
        Deferred = (generation, superseded) =>
            ((Func<Task>)(() => ((Func<Task<bool>>)(() => services.GetRequiredService<IPluginInstanceConvergence>().RunAsync(PluginConfigView.Of(generation), superseded)))
                .UntilSettledAsync(superseded))).AroundAsync(services),
    };
}
