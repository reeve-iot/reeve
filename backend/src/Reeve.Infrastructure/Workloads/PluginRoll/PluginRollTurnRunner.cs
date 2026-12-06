using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

internal sealed partial class PluginRollTurnRunner(
    IReplicaIdentity replicaIdentity,
    PluginRuntimeRecords runtimeRecords,
    PluginInstallBroadcaster broadcaster,
    IPluginInstallActivator activator,
    IPluginRuntimeState runtimeState,
    IPluginRollTurns turns,
    IPluginVersionPruner pruner,
    PluginRollTurnsInFlight inFlight,
    IOptions<PluginRollOptions> options,
    PluginRollMonotonicClock clock,
    ILogger<PluginRollTurnRunner> logger)
{
    public async Task RunAsync(PluginInstallEvent turn)
    {
        if (turn.IntentId is not { } intentId)
        {
            logger.LogWarning(
                "Plugin roll: dropping a turn of '{PluginTypeId}' {Version} for {TargetReplicaId} that names no update.",
                turn.PluginTypeId, turn.Version, turn.TargetReplicaId);
            return;
        }

        if (!string.Equals(turn.TargetReplicaId, replicaIdentity.ReplicaId, StringComparison.Ordinal))
        {
            return;
        }

        if (runtimeRecords.IsStopping || !await runtimeRecords.WaitForBootAsync(CancellationToken.None).ConfigureAwait(false))
        {
            LogTurnDeclinedStopping(logger, turn.PluginTypeId, turn.Version);
            return;
        }

        var started = false;
        string? replaced = null;
        var outcome = await broadcaster.RunUnderInstallLockAsync(
            turn,
            _ =>
            {
                started = true;
                return TakeTurnAsync(turn, intentId, version => replaced = version);
            },
            CancellationToken.None).ConfigureAwait(false);

        if (replaced is not null && Guid.TryParse(turn.RepositoryId, out var repositoryId))
        {
            await pruner.PruneAsync(repositoryId, turn.PluginTypeId, turn.Version, replaced, CancellationToken.None).ConfigureAwait(false);
        }

        if (!started)
        {
            LogTurnNotStarted(logger, turn.PluginTypeId, turn.Version, outcome.Reason);
        }
    }

    private async Task<ActivationOutcome> TakeTurnAsync(PluginInstallEvent turn, Guid intentId, Action<string> onSucceeded)
    {
        var type = turn.PluginTypeId;
        var target = turn.Version;
        if (AlreadyAtTarget(type, target))
        {
            await PublishAsync(type).ConfigureAwait(false);
            return ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "this replica already runs the target");
        }

        var replacedVersion = PluginVersionRetention.ReplacedVersion(() => runtimeState.Read(type), target);
        var turnId = Guid.NewGuid();
        var inFlightEntry = inFlight.Enter();
        ActivationOutcome? activation = null;
        try
        {
            if (runtimeRecords.IsStopping)
            {
                return ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "this replica is stopping");
            }

            if (!await ClaimAsync(type, intentId, target, turnId).ConfigureAwait(false))
            {
                return ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "the turn could not be claimed");
            }

            var (result, reason) = (TurnOutcome.Failed, "the turn ended before its outcome was decided");
            using var renewal = new CancellationTokenSource();
            var renewing = RenewUntilStoppedAsync(type, intentId, turnId, renewal.Token);
            try
            {
                (activation, var thrown) = await ActivateInsideTheTurnAsync(turn, intentId, turnId).ConfigureAwait(false);
                (result, reason) = activation is null
                    ? (TurnOutcome.Failed, thrown)
                    : TurnOutcomeFunction.Decide(activation, () => runtimeState.Read(type), target);
            }
            finally
            {
                await renewal.CancelAsync().ConfigureAwait(false);
                await EndRenewalAsync(renewing, type).ConfigureAwait(false);
                await ReleaseAsync(type, intentId, turnId, result, reason).ConfigureAwait(false);
                if (result == TurnOutcome.Succeeded && replacedVersion is not null)
                {
                    onSucceeded(replacedVersion);
                }
            }
        }
        finally
        {
            inFlightEntry.Dispose();
        }

        await PublishAsync(type).ConfigureAwait(false);
        return activation ?? ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "the activation threw");
    }

    private async Task<(ActivationOutcome? Activation, string Thrown)> ActivateInsideTheTurnAsync(
        PluginInstallEvent turn, Guid intentId, Guid turnId)
    {
        using var ambient = PluginRollAmbientTurn.Begin(turn.PluginTypeId, intentId, turnId);
        try
        {
            return (await activator.EnsureLocalAndActivateAsync(turn, CancellationToken.None).ConfigureAwait(false), "");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin roll: the activation of '{PluginTypeId}' {Version} threw.", turn.PluginTypeId, turn.Version);
            return (null, $"the activation threw: {ex.Message}");
        }
    }

    private bool AlreadyAtTarget(string type, string target)
    {
        try
        {
            var state = runtimeState.Read(type);
            return RollStates.Of(state.State, state.Version, state.SafeMode, target).TurnSkips;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin roll: the state of '{PluginTypeId}' could not be read before its turn.", type);
            return false;
        }
    }

    private async Task<bool> ClaimAsync(string type, Guid intentId, string target, Guid turnId)
    {
        try
        {
            if (await turns.ClaimAsync(type, intentId, target, replicaIdentity.ReplicaId, turnId, CancellationToken.None)
                    .ConfigureAwait(false))
            {
                return true;
            }

            LogTurnNotClaimed(logger, type, target, intentId);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin roll: the turn of '{PluginTypeId}' {Version} could not be claimed.", type, target);
            return false;
        }
    }

    private async Task RenewUntilStoppedAsync(string type, Guid intentId, Guid turnId, CancellationToken stop)
    {
        var interval = options.Value.TurnLease / 3;
        try
        {
            while (true)
            {
                await clock.Delay(interval, stop).ConfigureAwait(false);
                RenewResult renewed;
                try
                {
                    renewed = await turns.RenewAsync(type, intentId, turnId, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Plugin roll: renewing the turn of '{PluginTypeId}' threw; trying again.", type);
                    continue;
                }

                if (renewed != RenewResult.Renewed)
                {
                    logger.LogWarning("Plugin roll: the turn of '{PluginTypeId}' stopped renewing: {Result}.", type, renewed);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task EndRenewalAsync(Task renewing, string type)
    {
        try
        {
            await renewing.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin roll: the renewal of the turn of '{PluginTypeId}' ended with a fault.", type);
        }
    }

    private async Task ReleaseAsync(string type, Guid intentId, Guid turnId, TurnOutcome outcome, string reason)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!await turns.ReleaseAsync(
                            type, intentId, turnId, replicaIdentity.ReplicaId, outcome, reason, Guid.NewGuid(),
                            CancellationToken.None)
                        .ConfigureAwait(false))
                {
                    logger.LogWarning(
                        "Plugin roll: the release of the turn {TurnId} of '{PluginTypeId}' ({Outcome}) matched no row; the row "
                        + "was retried, given up or adopted since.",
                        turnId, type, outcome);
                }

                return;
            }
            catch (Exception ex) when (attempt < 2)
            {
                logger.LogWarning(ex, "Plugin roll: releasing the turn {TurnId} of '{PluginTypeId}' threw; trying once more.", turnId, type);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Plugin roll: releasing the turn {TurnId} of '{PluginTypeId}' failed twice.", turnId, type);
                return;
            }
        }
    }

    private async Task PublishAsync(string type)
    {
        try
        {
            await runtimeState.PublishNowAsync(type, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin roll: publishing the state of '{PluginTypeId}' threw.", type);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin roll: this replica is stopping; declining its turn of '{PluginTypeId}' {Version}.")]
    private static partial void LogTurnDeclinedStopping(ILogger logger, string pluginTypeId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin roll: the turn of '{PluginTypeId}' {Version} did not start here: {Reason}.")]
    private static partial void LogTurnNotStarted(ILogger logger, string pluginTypeId, string version, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin roll: the turn of '{PluginTypeId}' {Version} for update {IntentId} was not claimed: a turn is running, the walk is halted or given up, or the row belongs to another update.")]
    private static partial void LogTurnNotClaimed(ILogger logger, string pluginTypeId, string version, Guid intentId);
}
