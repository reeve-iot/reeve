using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Cluster;

public sealed class RecoveryRestartCoordinator(
    IRecoveryReplicaIdentity identity,
    IReplicaIdentity membershipIdentity,
    IReplicaBootStateStore replicaBootState,
    IRunningReplicas runningReplicas,
    IReplicaRequestRelay relay,
    IRecoveryHostTerminator terminator,
    IDeploymentCapabilities capabilities,
    ILogger<RecoveryRestartCoordinator> logger)
{
    public const string RestartRequestKind = "recovery.restart";

    internal static readonly TimeSpan AnswerBudget = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string CurrentReplicaId => identity.ReplicaId;

    public async Task<RecoveryRestartOutcome> RequestRestartAsync(
        string? requestedReplicaId,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.HostOperations, caller, "Restarting a replica is refused.");
        var self = identity.ReplicaId;
        var unnamed = string.IsNullOrWhiteSpace(requestedReplicaId);
        var target = unnamed ? self : requestedReplicaId!.Trim();
        if (!unnamed && string.Equals(target, self, StringComparison.Ordinal))
        {
            await RestartHereAsync($"recovery restart requested for replica '{self}'", cancellationToken);
            return new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.LocalRestartScheduled, self);
        }

        IReadOnlySet<string> running;
        try
        {
            running = await runningReplicas.ReadAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Recovery restart of {TargetReplicaId}: the cluster roster could not be read.", LogValue.Safe(target));
            return new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.TargetUnreachable, target);
        }

        if (unnamed)
        {
            if (running.Any(id => !string.Equals(id, membershipIdentity.ReplicaId, StringComparison.Ordinal)))
            {
                logger.LogWarning("Recovery restart refused: an unnamed restart requires the roster to hold only {MembershipReplicaId}.", membershipIdentity.ReplicaId);
                return new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.TargetRequired, string.Empty);
            }

            await RestartHereAsync($"recovery restart requested for replica '{self}'", cancellationToken);
            return new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.LocalRestartScheduled, self);
        }

        if (!running.Contains(target))
        {
            logger.LogWarning("Recovery restart refused: no running replica is named {TargetReplicaId} (this replica is {SelfReplicaId}).", LogValue.Safe(target), self);
            return new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.ReplicaNotRunning, target);
        }

        var payload = JsonSerializer.Serialize(
            new RecoveryRestartRequest(target, $"recovery restart requested via replica '{self}'"), JsonOptions);
        var answer = await relay.SendToReplicaAsync(target, RestartRequestKind, payload, AnswerBudget, cancellationToken);
        var kind = answer switch
        {
            ReplicaRelayOutcome.Answered { Reply: var stopping } when string.Equals(stopping, target, StringComparison.Ordinal)
                => RecoveryRestartOutcomeKind.RemoteRestartAcknowledged,
            ReplicaRelayOutcome.Answered or ReplicaRelayOutcome.TargetGone => RecoveryRestartOutcomeKind.ReplicaNotRunning,
            ReplicaRelayOutcome.NotTaken => RecoveryRestartOutcomeKind.TargetUnreachable,
            ReplicaRelayOutcome.NoAnswer => RecoveryRestartOutcomeKind.TargetNoAnswer,
            _ => RecoveryRestartOutcomeKind.TargetFailed,
        };

        logger.LogWarning("Recovery restart of {TargetReplicaId} requested via {SelfReplicaId}: {Outcome}.", LogValue.Safe(target), self, kind);
        return new RecoveryRestartOutcome(kind, target);
    }

    public async Task<string> HandleRestartRequestAsync(string payload, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Deserialize<RecoveryRestartRequest>(payload, JsonOptions);
        var self = identity.ReplicaId;
        if (request is null || !string.Equals(request.TargetReplicaId?.Trim(), self, StringComparison.Ordinal))
        {
            logger.LogWarning("Ignoring a recovery restart meant for {TargetReplicaId}; this replica is {SelfReplicaId}.", request?.TargetReplicaId, self);
            return self;
        }

        await RestartHereAsync($"recovery restart from a peer: {request.Reason}", cancellationToken);
        return self;
    }

    private async Task RestartHereAsync(string reason, CancellationToken cancellationToken)
    {
        await replicaBootState.ResetFailuresAsync(identity.ReplicaId, cancellationToken);
        terminator.ScheduleStop(reason);
    }
}
