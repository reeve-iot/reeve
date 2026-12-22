using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct PluginInstanceRow(string PluginTypeId, bool IsEnabled, long ConfigRevision);

public interface IPluginInstanceRowStore
{
    Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct);

    Task<PluginInstanceRow?> LoadForStartAsync(Guid id, IGeneration? generation, CancellationToken ct);
}

internal sealed class GenerationPluginInstanceRowStore(IPluginGenerationGuard guard) : IPluginInstanceRowStore
{
    public Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(Guid Id, string PluginTypeId)>>(guard.BeginBuild() is { } generation
            ? generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows
                .Where(row => row.Value.IsEnabled).Select(row => (row.Key, row.Value.PluginTypeId)).ToList()
            : []);

    public Task<PluginInstanceRow?> LoadForStartAsync(Guid id, IGeneration? generation, CancellationToken ct)
    {
        if (generation is null)
            throw new InvalidOperationException("A plugin instance start has no committed generation to build from.");
        return Task.FromResult(generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.TryGetValue(id, out var row)
            ? (PluginInstanceRow?)new PluginInstanceRow(row.PluginTypeId, row.IsEnabled, row.ConfigRevision)
            : null);
    }
}

internal static class PluginInstanceConfigRevision
{
    // PluginManagementService appends plugin_instance in the same transaction
    public static Task AdvanceAsync(ReeveDbContext db, Guid id, CancellationToken ct) =>
        db.PluginInstances
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ConfigRevision, p => p.ConfigRevision + 1), ct);
}
