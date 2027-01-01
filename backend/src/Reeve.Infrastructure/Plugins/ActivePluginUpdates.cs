using Microsoft.EntityFrameworkCore;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IActivePluginUpdates
{
    Task<Guid?> ForInstanceAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginUpdateIntent>> IntentsAsync(IReadOnlyCollection<Guid> intentIds, CancellationToken cancellationToken);

    Task<Guid?> ForRepositoryAsync(Guid repositoryId, CancellationToken cancellationToken);

    Task<ActivePluginUpdate?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken);

    TimeSpan PhaseBudget { get; }

    Task<string?> ContainerSourceAsync(string pluginTypeId, CancellationToken cancellationToken);
}

public sealed record PluginUpdateIntent(Guid Id, WorkloadUpdateOutcome Outcome, string? Error);

public sealed record PluginUpdateEnded(Guid PluginInstanceId, DateTimeOffset EndedAtUtc);

public sealed record ActivePluginUpdate(Guid IntentId, string ToVersion, DateTimeOffset LastProgressUtc)
{
    public bool IsProgressing(DateTimeOffset now, TimeSpan phaseBudget) => now - LastProgressUtc <= phaseBudget;
}

public sealed class ActivePluginUpdates(
    WorkloadsDbContext workloads,
    IActiveWorkloadIntentProvider intents,
    WorkloadUpdateOrchestratorOptions? orchestrator = null) : IActivePluginUpdates
{
    public Task<Guid?> ForInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
        => intents.GetActiveIntentIdAsync(instanceId, cancellationToken);

    public async Task<string?> ContainerSourceAsync(string pluginTypeId, CancellationToken cancellationToken)
        => await workloads.WorkloadGroups.AsNoTracking()
            .Where(module => module.GroupId == pluginTypeId)
            .Select(module => module.SourceKey)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<PluginUpdateIntent>> IntentsAsync(
        IReadOnlyCollection<Guid> intentIds, CancellationToken cancellationToken)
        => await workloads.WorkloadUpdateIntents.AsNoTracking()
            .Where(intent => intentIds.Contains(intent.Id))
            .Select(intent => new PluginUpdateIntent(intent.Id, intent.Outcome, intent.Error))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public TimeSpan PhaseBudget => LongestPhase(orchestrator ?? new WorkloadUpdateOrchestratorOptions());

    private static TimeSpan LongestPhase(WorkloadUpdateOrchestratorOptions timeouts) =>
        timeouts.HealthGateStageBudget > timeouts.RollbackTimeout ? timeouts.HealthGateStageBudget : timeouts.RollbackTimeout;

    public async Task<ActivePluginUpdate?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var instanceIds = await workloads.WorkloadInstances.AsNoTracking()
            .Where(row => row.GroupId == pluginTypeId)
            .Select(row => row.GroupInstanceId)
            .Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var open = new List<(Guid Id, string ToVersion, DateTimeOffset PhaseEnteredAtUtc)>();
        foreach (var instanceId in instanceIds)
        {
            if (await intents.GetActiveIntentIdAsync(instanceId, cancellationToken).ConfigureAwait(false) is not { } intentId)
            {
                continue;
            }

            var intent = await workloads.WorkloadUpdateIntents.AsNoTracking()
                .Where(row => row.Id == intentId)
                .Select(row => new { row.ToVersion, row.PhaseEnteredAtUtc })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (intent is not null)
            {
                open.Add((intentId, intent.ToVersion, intent.PhaseEnteredAtUtc));
            }
        }

        if (open.Count == 0)
        {
            return null;
        }

        var newest = open.OrderByDescending(i => i.PhaseEnteredAtUtc).ThenBy(i => i.Id).First();
        return new ActivePluginUpdate(newest.Id, newest.ToVersion, newest.PhaseEnteredAtUtc);
    }

    public async Task<Guid?> ForRepositoryAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        foreach (var instanceId in await InstancesLoadedFromAsync(repositoryId, cancellationToken).ConfigureAwait(false))
        {
            if (await intents.GetActiveIntentIdAsync(instanceId, cancellationToken).ConfigureAwait(false) is { } intentId)
            {
                return intentId;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<Guid>> InstancesLoadedFromAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var moduleRows = await workloads.WorkloadGroups.AsNoTracking()
            .Select(module => new { module.GroupId, module.SourceKey })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var sourcedHere = moduleRows
            .Where(module => Guid.TryParse(module.SourceKey, out var source) && source == repositoryId)
            .Select(module => module.GroupId)
            .Distinct()
            .ToList();
        if (sourcedHere.Count == 0)
        {
            return [];
        }

        var naming = workloads.WorkloadInstances
            .Where(row => sourcedHere.Contains(row.GroupId))
            .Select(row => row.GroupInstanceId);
        var rows = await workloads.WorkloadInstances.AsNoTracking()
            .Where(row => naming.Contains(row.GroupInstanceId))
            .OrderBy(row => row.GroupInstanceId).ThenBy(row => row.WorkloadId)
            .Select(row => new { row.GroupInstanceId, row.GroupId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return
        [
            .. rows.GroupBy(row => row.GroupInstanceId)
                .Where(instance => sourcedHere.Contains(instance.First().GroupId))
                .Select(instance => instance.Key),
        ];
    }
}
