using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Tests.Shared;

internal static class PluginViews
{
    public static IConfigView<PluginConfig> Over(ReeveDbContext db) => new ComputedConfigView<PluginConfig>(() =>
        FakePluginConfigView.Config(instances: PluginInstanceState.Build(
            db.PluginInstances.AsNoTracking()
                .Select(row => new { row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision, row.DisplayName })
                .AsEnumerable()
                .Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision, row.DisplayName)),
            null)));
}
