using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed partial class AppliedSnapshotPass(
    IEnumerable<IAppliedSnapshotExecution> executions,
    IReplicaRosterReader rosterReader,
    Func<OwnedContext, AppliedSnapshotTransactionFactory> fence,
    ILogger<AppliedSnapshotPass> logger)
{
    public const string FleetNotAgreedCode = "fleet_not_agreed";

    public const string EffectsNotDoneCode = "effects_not_done";

    public const string ExecutorLacksFeatureCode = "executor_lacks_feature";

    private const string EffectsFailedReason = "The activation effects failed and are repeated until they succeed.";

    private readonly IReadOnlyDictionary<string, IAppliedSnapshotExecution> executions =
        executions.ToDictionary(item => item.Feature, StringComparer.Ordinal);

    public async Task RunAsync(OwnedContext owner, AppliedSnapshotStore store, CancellationToken cancellationToken)
    {
        var begin = fence(owner);
        var heads = (await store.ReadHeadsAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(item => item.Feature, StringComparer.Ordinal);
        var roster = await rosterReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var features = executions.Keys
            .Concat(heads.Keys)
            .Concat(AppliedSnapshotFleet.DeclaredFeatures(roster.Agreeing, roster.Reports))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var feature in features)
        {
            try
            {
                executions.TryGetValue(feature, out var execution);
                await RunFeatureAsync(feature, execution, owner, store, begin, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OwnershipLostException && !cancellationToken.IsCancellationRequested
                && !DatabaseContention.IsDatabaseFault(exception))
            {
                logger.LogWarning("The applied snapshot of {Feature} was not processed ({ExceptionType}); the next pass tries again.", feature, exception.GetType().Name);
            }
        }
    }

    private async Task<AppliedSnapshotFleetView> ReadViewAsync(string feature, AppliedSnapshotStore store, CancellationToken cancellationToken)
    {
        var head = await store.ReadHeadAsync(feature, cancellationToken).ConfigureAwait(false);
        var roster = await rosterReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new AppliedSnapshotFleetView(head, roster);
    }

    private async Task RunFeatureAsync(
        string feature, IAppliedSnapshotExecution? execution, OwnedContext owner, AppliedSnapshotStore store,
        AppliedSnapshotTransactionFactory begin, CancellationToken cancellationToken)
    {
        var owed = await store.ReadHeadAsync(feature, cancellationToken).ConfigureAwait(false);
        int? failedVersion = null;
        if (execution is not null && owed?.ActiveVersion is { } active && owed.EffectsDoneVersion != active
            && !await RunEffectsAsync(execution, owner, store, begin, active, cancellationToken).ConfigureAwait(false))
            failedVersion = active;

        var view = await ReadViewAsync(feature, store, cancellationToken).ConfigureAwait(false);
        var head = view.Head;
        var effectsOwed = failedVersion is { } failed && head?.ActiveVersion == failed;
        var evaluation = AppliedSnapshotFleet.Evaluate(feature, view);
        if (evaluation.PendingSha is not { } pending)
        {
            if (head?.PendingSha is not null) await store.ClearRefusalAsync(feature, begin, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (evaluation.AgreedSha is not { } agreed || !string.Equals(agreed, pending, StringComparison.Ordinal))
        {
            await RefuseAsync(store, head, feature, pending, FleetNotAgreedCode, evaluation.Blocker ?? "The fleet has not agreed on a configuration", begin, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (effectsOwed)
        {
            await RefuseAsync(store, head, feature, pending, EffectsNotDoneCode, "The activation effects of the active version have not finished, so nothing new is activated until they succeed", begin, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (execution is null)
        {
            await RefuseAsync(store, head, feature, pending, ExecutorLacksFeatureCode, "The replica that applies snapshots runs a build that does not know this feature.", begin, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (execution.Candidate is not { } candidate || !string.Equals(candidate.Sha, agreed, StringComparison.Ordinal)) return;

        var verdict = await execution.JudgeAsync(candidate, cancellationToken).ConfigureAwait(false);
        if (!verdict.IsApplicable)
        {
            await RefuseAsync(store, head, feature, agreed, verdict.Code!, verdict.Reason!, begin, cancellationToken).ConfigureAwait(false);
            return;
        }

        var activation = await store.ActivateAsync(candidate.Sealed(), begin, view.Token, cancellationToken).ConfigureAwait(false);
        if (activation.Kind != AppliedSnapshotActivationKind.Activated) return;
        LogVersionActivated(logger, activation.Version, feature, candidate.Sha);
        await RunEffectsAsync(execution, owner, store, begin, activation.Version, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseAsync(
        AppliedSnapshotStore store, AppliedSnapshotHead? head, string feature, string sha, string code, string reason,
        AppliedSnapshotTransactionFactory begin, CancellationToken cancellationToken)
    {
        await store.RecordRefusalAsync(feature, sha, code, reason, begin, cancellationToken).ConfigureAwait(false);
        if (head is not null && string.Equals(head.PendingSha, sha, StringComparison.Ordinal) && string.Equals(head.PendingCode, code, StringComparison.Ordinal)
            && string.Equals(head.PendingReason, reason, StringComparison.Ordinal))
            return;
        LogDeclarationWaits(logger, sha, feature, code);
    }

    private async Task<bool> RunEffectsAsync(
        IAppliedSnapshotExecution execution, OwnedContext owner, AppliedSnapshotStore store, AppliedSnapshotTransactionFactory begin,
        int version, CancellationToken cancellationToken)
    {
        try
        {
            if ((await store.ReadHeadAsync(execution.Feature, cancellationToken).ConfigureAwait(false))?.ActiveVersion != version) return true;
            var activated = await store.ReadVersionAsync(execution.Feature, version, cancellationToken).ConfigureAwait(false)
                ?? throw new AppliedSnapshotEffectsException($"The activated version {version} is not stored.");
            owner.EnsureOwner();
            await execution.RunEffectsAsync(activated, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OwnershipLostException && !cancellationToken.IsCancellationRequested
            && !DatabaseContention.IsDatabaseFault(exception))
        {
            logger.LogWarning("The activation effects of {Feature} failed ({ExceptionType}); the next pass repeats them.", execution.Feature, exception.GetType().Name);
            await store.RecordEffectsFailureAsync(
                execution.Feature, version, exception is AppliedSnapshotEffectsException ? exception.Message : EffectsFailedReason, begin, cancellationToken)
                .ConfigureAwait(false);
            return false;
        }

        await store.MarkEffectsDoneAsync(execution.Feature, version, begin, cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Activated version {Version} of {Feature} (SHA {Sha}).")]
    private static partial void LogVersionActivated(ILogger logger, int version, string feature, string sha);

    [LoggerMessage(Level = LogLevel.Information, Message = "The declaration {Sha} of {Feature} waits: {Code}.")]
    private static partial void LogDeclarationWaits(ILogger logger, string sha, string feature, string code);
}
