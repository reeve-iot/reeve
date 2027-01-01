using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepOperations(
    IServiceScopeFactory scopes,
    IPluginOperations operations,
    IBackendReplicas replicas,
    IConfigView<UpkeepState> upkeep,
    TimeProvider time,
    ILogger<PluginUpkeepOperations> logger)
{
    public const string InterruptedCode = "interrupted";

    public const string UpdateAbandonedCode = "update_abandoned";

    public const string UpdateLastStepFailedCode = "update_last_step_failed";

    private HashSet<Guid> orphaned = [];

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        if (upkeep.TryGet() is not { } state)
        {
            return;
        }

        if (!state.OperationsOpen)
        {
            orphaned = [];
            return;
        }

        var open = await operations.OpenAsync(cancellationToken).ConfigureAwait(false);
        var orphanedBefore = orphaned;
        orphaned = Orphaned(open);
        foreach (var operation in open)
        {
            var left = orphaned.Contains(operation.Id) && orphanedBefore.Contains(operation.Id);
            await SettleAsync(operation, left, cancellationToken).ConfigureAwait(false);
        }
    }

    private HashSet<Guid> Orphaned(IReadOnlyList<PluginOperation> open)
    {
        var active = replicas.Active;
        return active.Any(replica => replica.ReplicaId == replicas.Self.ReplicaId)
            ? [.. open.Where(operation => !active.Any(replica => Began(replica, operation))).Select(operation => operation.Id)]
            : [];
    }

    private static bool Began(ReplicaInfo replica, PluginOperation operation) =>
        replica.ReplicaId == operation.ReplicaId && replica.StartedAt <= operation.StartedUtc;

    private async Task SettleAsync(PluginOperation operation, bool left, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var intents = operation.WorkloadUpdateIntentIds.Length > 0
                ? await scope.ServiceProvider.GetRequiredService<IActivePluginUpdates>()
                    .IntentsAsync(operation.WorkloadUpdateIntentIds, cancellationToken).ConfigureAwait(false)
                : [];
            if (Judge(operation, intents, left, time.GetUtcNow()) is { } ending)
            {
                await CloseAsync(scope.ServiceProvider, operation, ending, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PluginOperationEndedException)
        {
            LogEndedMeanwhile(logger, operation.Id, operation.PluginTypeId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotSettled(logger, operation.Id, operation.PluginTypeId, exception);
        }
    }

    private static Ending? Judge(
        PluginOperation operation, IReadOnlyList<PluginUpdateIntent> intents, bool left, DateTimeOffset now) =>
        intents switch
        {
            [] when !left && !NeverStarted(operation, now) => null,
            [] when operation.CommittedUtc is not null => new(PluginOperationOutcome.Completed, null, null),
            [] => new(PluginOperationOutcome.Interrupted, InterruptedCode, Interrupted(operation.Kind)),
            _ when intents.Any(intent => intent.Outcome == WorkloadUpdateOutcome.InProgress) => null,
            _ => Ended(operation, intents),
        };

    private static bool NeverStarted(PluginOperation operation, DateTimeOffset now) =>
        operation is { Phase: PluginOperationPhase.UpdatingContainers, CommittedUtc: null }
        && now - operation.ChangedUtc > PluginReleaseInstaller.Deadline;

    private static Ending Ended(PluginOperation operation, IReadOnlyList<PluginUpdateIntent> intents)
    {
        var failed = operation.WorkloadUpdateIntentIds
            .Select(id => intents.FirstOrDefault(intent => intent.Id == id))
            .Where(intent => intent is not null && intent.Outcome != WorkloadUpdateOutcome.Completed)
            .Select(intent => intent!)
            .OrderByDescending(intent => intent.Outcome == WorkloadUpdateOutcome.RollbackFailed)
            .ToList();
        var detail = DetailOf(failed, intents.Count);
        if (operation.CommittedUtc is not null)
        {
            return failed.Count == 0
                ? new(PluginOperationOutcome.Completed, null, null)
                : new(PluginOperationOutcome.LastStepFailed, UpdateLastStepFailedCode, LastStepFailed(detail));
        }

        if (operation.AbandonRequestedUtc is not null)
        {
            return new(PluginOperationOutcome.Abandoned, UpdateAbandonedCode, detail ?? RolledBackReason);
        }

        return failed.Any(intent => intent.Outcome == WorkloadUpdateOutcome.RollbackFailed)
            ? new(PluginOperationOutcome.RollbackFailed, PluginAnomalyCodes.UpdateRollbackFailed, detail ?? RollbackFailedReason)
            : new(PluginOperationOutcome.RolledBack, PluginAnomalyCodes.UpdateRolledBack, detail ?? RolledBackReason);
    }

    private static string? DetailOf(IReadOnlyList<PluginUpdateIntent> failed, int members)
    {
        var errors = failed
            .Select(intent => intent.Error)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (errors.Count == 0)
        {
            return null;
        }

        var joined = string.Join(" ", errors);
        return members > 1 ? $"{failed.Count} of {members} instances: {joined}" : joined;
    }

    private async Task CloseAsync(
        IServiceProvider scoped, PluginOperation operation, Ending ending, CancellationToken cancellationToken)
    {
        var dropsCandidate = operation is { CommittedUtc: null, Candidate: not null };
        if (!await operations.ConcludeAsync(operation, ending.Outcome, ending.Code, ending.Reason, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (ending.Code is { } code)
        {
            LogClosed(logger, operation.Kind, operation.PluginTypeId, operation.ReplicaId, code, ending.Reason!);
        }

        if (dropsCandidate)
        {
            await scoped.GetRequiredService<PluginConsentRefresh>()
                .RefreshAsync(operation.PluginTypeId, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string LastStepFailed(string? detail)
    {
        const string runs = "The new version runs, but the last step of its update failed.";
        return string.IsNullOrWhiteSpace(detail) ? runs : $"{runs} {detail}";
    }

    private static string Interrupted(PluginOperationKind kind) => kind == PluginOperationKind.Uninstall
        ? "This operation was interrupted before it ended. If the plugin is still listed, uninstall it again."
        : "This operation was interrupted before it ended. Nothing is half installed. Start it again.";

    private const string RolledBackReason = "The update of the plugin's containers failed. The version before it is back.";

    private const string RollbackFailedReason =
        "The update of the plugin's containers failed and the version before it could not be put back.";

    private sealed record Ending(PluginOperationOutcome Outcome, string? Code, string? Reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The operation {OperationId} of the plugin '{PluginTypeId}' ended while it was settled.")]
    private static partial void LogEndedMeanwhile(ILogger logger, Guid operationId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operation {OperationId} of the plugin '{PluginTypeId}' could not be settled; the next pass tries again.")]
    private static partial void LogNotSettled(ILogger logger, Guid operationId, string pluginTypeId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closed the {Kind} of the plugin '{PluginTypeId}' that replica {ReplicaId} began as failed ({Code}): {Reason}")]
    private static partial void LogClosed(ILogger logger, PluginOperationKind kind, string pluginTypeId, string replicaId, string code, string reason);
}
