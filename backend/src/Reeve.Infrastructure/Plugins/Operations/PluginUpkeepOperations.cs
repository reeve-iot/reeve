using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepOperations(
    IServiceScopeFactory scopes,
    IPluginOperations operations,
    IBackendReplicas replicas,
    IConfigView<UpkeepState> upkeep,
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

        if (!state.OperationsOpen && !state.GrantsStaged)
        {
            orphaned = [];
            return;
        }

        var open = await operations.OpenAsync(cancellationToken).ConfigureAwait(false);
        var orphanedBefore = orphaned;
        orphaned = Orphaned(open);
        foreach (var operation in open)
        {
            var left = operation.Phase == PluginOperationPhase.UpdatingContainers
                || (orphaned.Contains(operation.Id) && orphanedBefore.Contains(operation.Id));
            await SettleAsync(operation, left, cancellationToken).ConfigureAwait(false);
        }

        await SettleGrantsWithoutOperationAsync(cancellationToken).ConfigureAwait(false);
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
            var update = operation.ToVersion is { } version
                ? await scope.ServiceProvider.GetRequiredService<IActivePluginUpdates>()
                    .RolloutOutcomeAsync(operation.PluginTypeId, version, operation.StartedUtc, cancellationToken).ConfigureAwait(false)
                : null;
            if (update is null && !left)
            {
                return;
            }

            if (update?.State == PluginUpdateOutcomeState.InProgress
                || !await scope.ServiceProvider.GetRequiredService<PluginUpkeepGrants>()
                    .SettleOfTypeAsync(operation.PluginTypeId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await CloseAsync(scope.ServiceProvider, operation, update, cancellationToken).ConfigureAwait(false);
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

    private async Task CloseAsync(
        IServiceProvider scoped, PluginOperation operation, PluginUpdateOutcome? update, CancellationToken cancellationToken)
    {
        if (update?.State == PluginUpdateOutcomeState.Completed)
        {
            await operations.DoneAsync(operation.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (code, reason) = update switch
        {
            null => (InterruptedCode, Interrupted(operation.Kind)),
            { State: PluginUpdateOutcomeState.RollbackFailed }
                when await NewVersionRunsAsync(scoped, operation, cancellationToken).ConfigureAwait(false) =>
                (UpdateLastStepFailedCode, LastStepFailed(update.Detail)),
            _ => (CodeOf(update.State), ReasonOf(update)),
        };
        await operations.FailAsync(operation.Id, code, reason, cancellationToken).ConfigureAwait(false);
        LogClosed(logger, operation.Kind, operation.PluginTypeId, operation.ReplicaId, code, reason);
    }

    private static Task<bool> NewVersionRunsAsync(IServiceProvider scoped, PluginOperation operation, CancellationToken cancellationToken) =>
        scoped.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking().AnyAsync(
            installation => installation.PluginTypeId == operation.PluginTypeId
                && installation.RepositoryId == operation.RepositoryId
                && installation.InstalledVersion == operation.ToVersion,
            cancellationToken);

    private static string LastStepFailed(string? detail)
    {
        const string runs = "The new version runs, but the last step of its update failed.";
        return string.IsNullOrWhiteSpace(detail) ? runs : $"{runs} {detail}";
    }

    private static string Interrupted(PluginOperationKind kind) => kind == PluginOperationKind.Uninstall
        ? "This operation was interrupted before it ended. If the plugin is still listed, uninstall it again."
        : "This operation was interrupted before it ended. Nothing is half installed. Start it again.";

    private static string CodeOf(PluginUpdateOutcomeState state) => state switch
    {
        PluginUpdateOutcomeState.RolledBack => PluginAnomalyCodes.UpdateRolledBack,
        PluginUpdateOutcomeState.Abandoned => UpdateAbandonedCode,
        _ => PluginAnomalyCodes.UpdateRollbackFailed,
    };

    private static string ReasonOf(PluginUpdateOutcome update) =>
        !string.IsNullOrWhiteSpace(update.Detail) ? update.Detail
        : update.State == PluginUpdateOutcomeState.RollbackFailed
            ? "The update of the plugin's containers failed and the version before it could not be put back."
            : "The update of the plugin's containers failed. The version before it is back.";

    private async Task SettleGrantsWithoutOperationAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        foreach (var grantId in await scope.ServiceProvider.GetRequiredService<PluginUpkeepGrants>()
                     .StagedWithoutOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await using var own = scopes.CreateAsyncScope();
                await own.ServiceProvider.GetRequiredService<PluginUpkeepGrants>()
                    .SettleAsync(grantId, StagedUpdateGrant.UnobservedRolloutLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogGrantNotSettled(logger, grantId, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The operation {OperationId} of the plugin '{PluginTypeId}' ended while it was settled.")]
    private static partial void LogEndedMeanwhile(ILogger logger, Guid operationId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operation {OperationId} of the plugin '{PluginTypeId}' could not be settled; the next pass tries again.")]
    private static partial void LogNotSettled(ILogger logger, Guid operationId, string pluginTypeId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closed the {Kind} of the plugin '{PluginTypeId}' that replica {ReplicaId} began as failed ({Code}): {Reason}")]
    private static partial void LogClosed(ILogger logger, PluginOperationKind kind, string pluginTypeId, string replicaId, string code, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The staged update of the plugin grant {GrantId} could not be settled; the next pass tries again.")]
    private static partial void LogGrantNotSettled(ILogger logger, Guid grantId, Exception exception);
}
