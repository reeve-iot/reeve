using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public delegate Task AppliedSnapshotSeeder<in TConfig>(TConfig config, ReeveDbContext db, CancellationToken cancellationToken)
    where TConfig : class;

public interface IAppliedSnapshotUnmanage
{
    Task<int> RunAsync(ReeveDbContext db, IChangeLog changeLog, string replicaId, CancellationToken cancellationToken);
}

public sealed class AppliedSnapshotCarryOverException(string reason) : InvalidOperationException($"The active snapshot cannot be carried over: {reason}.")
{
    public string Reason { get; } = reason;
}

public sealed class AppliedSnapshotReleaseException(string feature, Exception inner)
    : InvalidOperationException($"The active snapshot of '{feature}' was not released.", inner)
{
    public string Feature { get; } = feature;

    public string Reason => InnerException is AppliedSnapshotCarryOverException carryOver
        ? carryOver.Message
        : $"The active snapshot could not be carried back into the rows ({InnerException?.GetType().Name}).";
}

internal interface IAppliedSnapshotUnmanageTarget
{
    string Feature { get; }

    Task SeedAsync(string document, ReeveDbContext db, CancellationToken cancellationToken);
}

internal sealed class AppliedSnapshotUnmanager(IEnumerable<IAppliedSnapshotUnmanageTarget> targets, TimeProvider time) : IAppliedSnapshotUnmanage
{
    private readonly IReadOnlyList<IAppliedSnapshotUnmanageTarget> targets = targets.ToArray();

    public async Task<int> RunAsync(ReeveDbContext db, IChangeLog changeLog, string replicaId, CancellationToken cancellationToken)
    {
        var released = 0;
        var failures = new List<Exception>();
        foreach (var target in targets)
        {
            try
            {
                if (await ReleaseAsync(target, db, changeLog, replicaId, cancellationToken).ConfigureAwait(false)) released++;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                failures.Add(new AppliedSnapshotReleaseException(target.Feature, exception));
            }
        }

        if (failures.Count > 0) throw new AggregateException("A snapshot could not be carried back into its rows.", failures);
        return released;
    }

    private async Task<bool> ReleaseAsync(IAppliedSnapshotUnmanageTarget target, ReeveDbContext db, IChangeLog changeLog, string replicaId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var feature = target.Feature;
        var locked = await db.AppliedSnapshotHeads
            .FromSql($"SELECT * FROM core.applied_snapshot_heads WHERE feature = {feature} AND active_version IS NOT NULL FOR UPDATE")
            .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        if (locked.Count == 0) return false;

        var active = locked[0].ActiveVersion!.Value;
        var document = await db.AppliedSnapshotVersions.AsNoTracking()
            .Where(version => version.Feature == feature && version.Version == active)
            .Select(version => version.Document).SingleAsync(cancellationToken).ConfigureAwait(false);
        await target.SeedAsync(document, db, cancellationToken).ConfigureAwait(false);

        var now = time.GetUtcNow();
        await db.AppliedSnapshotVersions.Where(version => version.Feature == feature && version.Version == active)
            .ExecuteUpdateAsync(set => set.SetProperty(version => version.SupersededAtUtc, now), cancellationToken).ConfigureAwait(false);
        await db.AppliedSnapshotHeads.Where(head => head.Feature == feature)
            .ExecuteUpdateAsync(set => set
                .SetProperty(head => head.ActiveVersion, (int?)null)
                .SetProperty(head => head.EffectsDoneVersion, (int?)null)
                .SetProperty(head => head.PendingSha, (string?)null)
                .SetProperty(head => head.PendingCode, (string?)null)
                .SetProperty(head => head.PendingReason, (string?)null)
                .SetProperty(head => head.PendingSinceUtc, (DateTimeOffset?)null)
                .SetProperty(head => head.EffectsError, (string?)null)
                .SetProperty(head => head.EffectsFailingSinceUtc, (DateTimeOffset?)null)
                .SetProperty(head => head.ReleasedBy, (string?)replicaId)
                .SetProperty(head => head.ReleasedAtUtc, (DateTimeOffset?)now), cancellationToken).ConfigureAwait(false);
        await changeLog.AppendAsync(transaction.GetDbTransaction(), [new ChangeEntry(AppliedSnapshotReconciler.Type, feature)], cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}

internal sealed class AppliedSnapshotUnmanageTarget<TConfig>(
    IAppliedSnapshotDescriptor<TConfig> feature,
    AppliedSnapshotCodec<TConfig> codec,
    IDataProtectionProvider protection,
    ISecretResolver resolver,
    IKnownSecretRegistry registry,
    AppliedSnapshotBudget budget,
    TimeProvider time,
    AppliedSnapshotSeeder<TConfig> seeder) : IAppliedSnapshotUnmanageTarget
    where TConfig : class
{
    public string Feature { get; } = feature.Feature;

    public async Task SeedAsync(string document, ReeveDbContext db, CancellationToken cancellationToken)
    {
        if (JsonNode.Parse(document) is not JsonObject root || root[AppliedSnapshotJson.ConfigKey] is not JsonObject config)
            throw new AppliedSnapshotCarryOverException("it is not a snapshot document");
        if (codec.Unprotect(config, protection.CreateProtector(feature.DataProtectionPurpose)) is { } problem)
            throw new AppliedSnapshotCarryOverException(problem);

        using var deadline = new CancellationTokenSource(budget.Resolution, time);
        var material = await codec.MaterialiseAsync(config, resolver, registry, AppliedSnapshotJson.ActiveRole, deadline.Token, cancellationToken, tolerateUnresolved: true)
            .ConfigureAwait(false);
        if (material.Unreachable.Count > 0)
            throw new AppliedSnapshotCarryOverException(
                $"the secret source of {string.Join(", ", material.Unreachable)} did not answer, and carrying the snapshot over now would leave them not set");
        if (material.Config is not { } seed)
            throw new AppliedSnapshotCarryOverException(material.Problem ?? "it holds no configuration");
        await seeder(seed, db, cancellationToken).ConfigureAwait(false);
    }
}

public sealed partial class AppliedSnapshotUnmanageService(
    IServiceScopeFactory scopes,
    IRecoveryReplicaIdentity identity,
    IReplicaPhase phase,
    AppliedSnapshotUnmanageProgress progress,
    AppliedSnapshotIssues issues,
    ILogger<AppliedSnapshotUnmanageService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReleaseAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            progress.MarkEnded();
        }
    }

    private async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            var seen = phase.Current;
            while (seen == ReplicaPhase.Starting)
            {
                seen = await phase.WaitForChangeAsync(seen, cancellationToken).ConfigureAwait(false);
            }

            if (seen == ReplicaPhase.Exited) return;

            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IAppliedSnapshotUnmanage>() is not { } unmanage) return;
            var released = await unmanage.RunAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), scope.ServiceProvider.GetRequiredService<IChangeLog>(), identity.ReplicaId, cancellationToken)
                .ConfigureAwait(false);
            if (released > 0) LogSnapshotsCarriedBack(logger, released);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError("An applied snapshot could not be carried back into its rows ({ExceptionType}); it stays active.", exception.GetType().Name);
            foreach (var failure in (exception as AggregateException)?.InnerExceptions.OfType<AppliedSnapshotReleaseException>() ?? [])
            {
                logger.LogError("The active snapshot of {Feature} stays active: {Reason}", failure.Feature, failure.Reason);
                issues.Set(failure.Feature, AppliedSnapshotIssueSource.Unmanage, $"{failure.Reason} The section is no longer declared, but this replica keeps running the active snapshot and the feature's settings edits do not take effect until it is released. Restart this replica to try again.");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied snapshots of {Count} features were carried back into their rows.")]
    private static partial void LogSnapshotsCarriedBack(ILogger logger, int count);
}
