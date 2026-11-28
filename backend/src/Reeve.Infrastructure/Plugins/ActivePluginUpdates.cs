using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IActivePluginUpdates
{
    Task<Guid?> ForInstanceAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<string?> TargetVersionAsync(Guid intentId, CancellationToken cancellationToken);

    Task<Guid?> ForRepositoryAsync(Guid repositoryId, CancellationToken cancellationToken);

    Task<ActivePluginUpdate?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task<PluginUpdateOutcome?> RolloutOutcomeAsync(
        string pluginTypeId, string version, DateTimeOffset since, CancellationToken cancellationToken);

    Task<PluginIntentTarget?> IntentAsync(Guid intentId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginUpdateEnded>> EndedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);
}

public sealed record PluginUpdateEnded(Guid PluginInstanceId, DateTimeOffset EndedAtUtc);

public enum PluginUpdateOutcomeState
{
    InProgress = 0,
    Completed = 1,
    RolledBack = 2,
    RollbackFailed = 3,

    Abandoned = 4,
}

public sealed record PluginIntentTarget(string PluginTypeId, string ToVersion);

public sealed record PluginUpdateOutcome(PluginUpdateOutcomeState State, string? FromVersion, string ToVersion, string? Detail);

public sealed record ActivePluginUpdate(
    Guid IntentId, string ToVersion, DateTimeOffset LastProgressUtc, TimeSpan PhaseBudget)
{
    public bool IsProgressing(DateTimeOffset now) => now - LastProgressUtc <= PhaseBudget;
}

public sealed class ActivePluginUpdates(
    WorkloadsDbContext workloads,
    IActiveWorkloadIntentProvider intents,
    IOptions<PluginRollOptions>? roll = null,
    WorkloadUpdateOrchestratorOptions? orchestrator = null,
    IOwnershipCoordinationMode? coordination = null) : IActivePluginUpdates
{
    public Task<Guid?> ForInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
        => intents.GetActiveIntentIdAsync(instanceId, cancellationToken);

    public async Task<PluginUpdateOutcome?> RolloutOutcomeAsync(
        string pluginTypeId, string version, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var instanceIds = workloads.WorkloadInstances.AsNoTracking()
            .Where(row => row.GroupId.ToLower() == key)
            .Select(row => row.GroupInstanceId);

        var rollout = await workloads.WorkloadUpdateIntents.AsNoTracking()
            .Where(row => instanceIds.Contains(row.GroupInstanceId)
                && row.ToVersion == version
                && (row.CompletedAtUtc == null || row.CompletedAtUtc >= since))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return Aggregate([.. rollout.Select(IntentReading.Of)]);
    }

    public async Task<PluginIntentTarget?> IntentAsync(Guid intentId, CancellationToken cancellationToken)
    {
        var intent = await workloads.WorkloadUpdateIntents.AsNoTracking()
            .Where(row => row.Id == intentId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (intent is null)
        {
            return null;
        }

        var pluginTypeId = await workloads.WorkloadInstances.AsNoTracking()
            .Where(row => row.GroupInstanceId == intent.GroupInstanceId)
            .Select(row => row.GroupId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return pluginTypeId is null ? null : new PluginIntentTarget(pluginTypeId, intent.ToVersion);
    }

    public async Task<IReadOnlyList<PluginUpdateEnded>> EndedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken)
        => await workloads.WorkloadUpdateIntents.AsNoTracking()
            .Where(intent => intent.CompletedAtUtc != null && intent.CompletedAtUtc > since)
            .Select(intent => new PluginUpdateEnded(intent.GroupInstanceId, intent.CompletedAtUtc!.Value))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    internal const string OperatorAbandonReasonPrefix = "Update abandoned by operator";

    internal readonly record struct IntentReading(
        Guid Id, WorkloadUpdateOutcome Outcome, string? Error, DateTimeOffset CreatedAtUtc, string? FromVersion, string ToVersion)
    {
        public static IntentReading Of(WorkloadUpdateIntent intent)
            => new(intent.Id, intent.Outcome, intent.Error, intent.CreatedAtUtc, intent.FromVersion, intent.ToVersion);
    }

    internal static PluginUpdateOutcomeState Classify(IntentReading intent)
    {
        var state = intent.Outcome switch
        {
            WorkloadUpdateOutcome.Completed => PluginUpdateOutcomeState.Completed,
            WorkloadUpdateOutcome.RolledBack => PluginUpdateOutcomeState.RolledBack,
            WorkloadUpdateOutcome.RollbackFailed => PluginUpdateOutcomeState.RollbackFailed,
            _ => PluginUpdateOutcomeState.InProgress,
        };
        return state is PluginUpdateOutcomeState.RolledBack
            && intent.Error?.StartsWith(OperatorAbandonReasonPrefix, StringComparison.Ordinal) == true
                ? PluginUpdateOutcomeState.Abandoned
                : state;
    }

    internal static PluginUpdateOutcome? Aggregate(IReadOnlyCollection<IntentReading> rollout)
    {
        if (rollout.Count == 0)
        {
            return null;
        }

        var standings = rollout.Select(intent => (Intent: intent, State: Classify(intent))).ToList();
        var state = new[]
        {
            PluginUpdateOutcomeState.InProgress,
            PluginUpdateOutcomeState.RollbackFailed,
            PluginUpdateOutcomeState.Abandoned,
            PluginUpdateOutcomeState.RolledBack,
        }.FirstOrDefault(candidate => standings.Any(s => s.State == candidate), PluginUpdateOutcomeState.Completed);

        var decisive = standings.Where(s => s.State == state).Select(s => s.Intent).OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).ToList();
        var first = rollout.OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).First();
        var error = decisive.Select(i => i.Error).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        var detail = error is not null && rollout.Count > 1 ? $"{decisive.Count} of {rollout.Count} instances: {error}" : error;
        return new PluginUpdateOutcome(state, first.FromVersion, first.ToVersion, detail);
    }

    public async Task<string?> TargetVersionAsync(Guid intentId, CancellationToken cancellationToken)
        => await workloads.WorkloadUpdateIntents.AsNoTracking()
            .Where(intent => intent.Id == intentId)
            .Select(intent => intent.ToVersion)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    internal static TimeSpan PhaseBudget(PluginRollOptions turns, WorkloadUpdateOrchestratorOptions timeouts, bool clustered)
    {
        var rollingSeconds = (double)turns.TurnBudgetSeconds * PluginRollFleet.SizeOf(turns, clustered);
        var rolling = rollingSeconds >= TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.MaxValue
            : TimeSpan.FromSeconds(rollingSeconds);
        return new[] { rolling, timeouts.HealthGateStageBudget, timeouts.RollbackTimeout }.Max();
    }

    public async Task<ActivePluginUpdate?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var instanceIds = await workloads.WorkloadInstances.AsNoTracking()
            .Where(row => row.GroupId.ToLower() == key)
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
        var budget = PhaseBudget(
            roll?.Value ?? new PluginRollOptions(), orchestrator ?? new WorkloadUpdateOrchestratorOptions(),
            coordination?.IsClustered ?? false);
        return new ActivePluginUpdate(newest.Id, newest.ToVersion, newest.PhaseEnteredAtUtc, budget);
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
            .Select(module => module.GroupId.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (sourcedHere.Count == 0)
        {
            return [];
        }

        var naming = workloads.WorkloadInstances
            .Where(row => sourcedHere.Contains(row.GroupId.ToLower()))
            .Select(row => row.GroupInstanceId);
        var rows = await workloads.WorkloadInstances.AsNoTracking()
            .Where(row => naming.Contains(row.GroupInstanceId))
            .OrderBy(row => row.GroupInstanceId).ThenBy(row => row.WorkloadId)
            .Select(row => new { row.GroupInstanceId, row.GroupId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return
        [
            .. rows.GroupBy(row => row.GroupInstanceId)
                .Where(instance => sourcedHere.Contains(instance.First().GroupId.ToLowerInvariant()))
                .Select(instance => instance.Key),
        ];
    }
}
