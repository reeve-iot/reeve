using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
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

internal readonly record struct InstanceReading(InstanceRowFacts? Facts, PluginConfig? BuiltOn);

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

internal sealed class GenerationInstanceFacts(IConfigView<PluginConfig> view, IServiceScopeFactory scopes) : IPooledInstanceFacts
{
    public event Action? Changed
    {
        add => view.Changed += value;
        remove => view.Changed -= value;
    }

    public InstanceReading Current(Guid instanceId)
    {
        var config = view.TryGet();
        return config?.Instances.Rows.GetValueOrDefault(instanceId) is { } row
            ? new InstanceReading(
                new InstanceRowFacts(
                    row.PluginTypeId,
                    row.IsEnabled,
                    row.ConfigRevision,
                    config.Types.Types.GetValueOrDefault(PluginTypeState.Fold(row.PluginTypeId)),
                    config.Assignments.TryPoolOf(row.PluginTypeId),
                    GrantOf(config, row.PluginTypeId)),
                config)
            : new InstanceReading(null, config);
    }

    public async Task<InstanceReading> LoadAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => new { instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var config = view.TryGet();
        if (row is null)
        {
            return new InstanceReading(null, config);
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
                GrantOf(config, typeId)),
            config);
    }

    private static PluginGrantTypeState GrantOf(PluginConfig? config, string pluginTypeId) =>
        config?.Grants.KeyState(pluginTypeId) ?? PluginGrantTypeState.None;
}
