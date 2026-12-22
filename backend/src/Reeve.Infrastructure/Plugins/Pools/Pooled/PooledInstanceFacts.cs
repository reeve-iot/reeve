using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record InstanceRowFacts(
    string PluginTypeId, bool IsEnabled, long ConfigRevision, PluginTypeEntry? Type, string? PoolId, PluginGrantTypeState Grant)
{
    public bool Equals(InstanceRowFacts? other) =>
        other is not null
        && string.Equals(PluginTypeId, other.PluginTypeId, StringComparison.Ordinal)
        && IsEnabled == other.IsEnabled
        && ConfigRevision == other.ConfigRevision
        && Type == other.Type
        && string.Equals(PoolId, other.PoolId, StringComparison.Ordinal)
        && (ReferenceEquals(Grant, other.Grant) || Grant.Matches(other.Grant));

    public override int GetHashCode() => HashCode.Combine(PluginTypeId, IsEnabled, ConfigRevision, Type, PoolId);
}

internal readonly record struct InstanceReading(InstanceRowFacts? Facts, IGeneration? BuiltOn);

internal interface IPooledInstanceFacts
{
    event Action? Changed;

    InstanceReading Current(Guid instanceId);

    Task<InstanceReading> LoadAsync(Guid instanceId, CancellationToken cancellationToken);
}

internal static class InstanceRefusals
{
    public static string? Of(Guid instanceId, InstanceRowFacts? facts, string? askingPoolId) => facts switch
    {
        null => $"Plugin instance {instanceId} is not known to the backend.",
        { IsEnabled: false } => $"Plugin instance {instanceId} is disabled.",
        _ when PluginTypeState.Uninstalled(facts.Type) => $"The plugin type '{facts.PluginTypeId}' of plugin instance {instanceId} is uninstalled.",
        { PoolId: null } => $"The plugin type '{facts.PluginTypeId}' of plugin instance {instanceId} is not assigned to a pool.",
        { PoolId: var assigned } when askingPoolId is not null && !string.Equals(assigned, askingPoolId, StringComparison.Ordinal) =>
            $"The plugin type of plugin instance {instanceId} is not assigned to the pool that asked.",
        _ => null,
    };
}

internal sealed class GenerationInstanceFacts(IClusterGenerations generations, IServiceScopeFactory scopes) : IPooledInstanceFacts, IGenerationView
{
    private (object Instances, object Types, object Assignments)? observed;

    public event Action? Changed;

    public InstanceReading Current(Guid instanceId)
    {
        var generation = generations.Current;
        var row = generation?.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.GetValueOrDefault(instanceId);
        return new InstanceReading(
            row is null
                ? null
                : new InstanceRowFacts(
                    row.PluginTypeId,
                    row.IsEnabled,
                    row.ConfigRevision,
                    generation!.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Types.GetValueOrDefault(PluginTypeState.Fold(row.PluginTypeId)),
                    generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).TryPoolOf(row.PluginTypeId),
                    GrantOf(generation, row.PluginTypeId)),
            generation);
    }

    public async Task<InstanceReading> LoadAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => new { instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var generation = generations.Current;
        if (row is null)
        {
            return new InstanceReading(null, generation);
        }

        var typeId = row.PluginTypeId;
        var assignments = await db.PluginPoolAssignments.AsNoTracking()
            .Where(assignment => assignment.PluginTypeId == typeId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var installations = await db.PluginInstallations.AsNoTracking()
            .Where(installation => installation.PluginTypeId == typeId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var uninstalls = await db.PluginUninstallTombstones.AsNoTracking()
            .Where(tombstone => tombstone.TypeId == typeId)
            .Select(tombstone => new { tombstone.TypeId, tombstone.UninstalledUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new InstanceReading(
            new InstanceRowFacts(
                typeId,
                row.IsEnabled,
                row.ConfigRevision,
                PluginTypeState.Build(installations, [.. uninstalls.Select(uninstall => (uninstall.TypeId, uninstall.UninstalledUtc))], null)
                    .Types.GetValueOrDefault(PluginTypeState.Fold(typeId)),
                PluginPoolAssignmentState.Build(assignments, null).TryPoolOf(typeId),
                GrantOf(generation, typeId)),
            generation);
    }

    void IGenerationView.Observe(IGeneration generation)
    {
        var now = (
            generation.Get(PluginInstanceConvergence.AggregateType),
            generation.Get(PluginTypeCatchUp.AggregateType),
            generation.Get(PluginPoolAssignmentState.AggregateType));
        if (observed == now)
        {
            return;
        }

        observed = now;
        Changed?.Invoke();
    }

    private static PluginGrantTypeState GrantOf(IGeneration? generation, string pluginTypeId) =>
        generation?.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).KeyState(pluginTypeId) ?? PluginGrantTypeState.None;
}
