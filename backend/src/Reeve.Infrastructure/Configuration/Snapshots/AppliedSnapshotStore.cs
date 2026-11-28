using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed record AppliedSnapshotHead(
    string Feature,
    int? ActiveVersion,
    string? ActiveSha,
    int LastVersion,
    string? PendingSha,
    string? PendingCode,
    string? PendingReason,
    DateTimeOffset? PendingSince,
    int? EffectsDoneVersion,
    string? EffectsError,
    DateTimeOffset? EffectsFailingSince,
    string? ReleasedBy,
    DateTimeOffset? ReleasedAt);

internal sealed record AppliedSnapshotVersionRecord(
    string Feature, int Version, string Sha, string Document, DateTimeOffset CreatedAt, DateTimeOffset? SupersededAt);

internal enum AppliedSnapshotActivationKind
{
    Activated,
    AlreadyActive,
    HeadChanged
}

internal sealed record AppliedSnapshotEvaluatedHead(int? ActiveVersion, DateTimeOffset? ReleasedAt)
{
    public static AppliedSnapshotEvaluatedHead Of(AppliedSnapshotHead? head) => new(head?.ActiveVersion, head?.ReleasedAt);
}

internal sealed record AppliedSnapshotActivation(AppliedSnapshotActivationKind Kind, int Version);

internal interface IAppliedSnapshotTransaction : IAsyncDisposable
{
    DbTransaction Transaction { get; }

    Task CommitAsync(CancellationToken cancellationToken);
}

internal delegate Task<IAppliedSnapshotTransaction> AppliedSnapshotTransactionFactory(ReeveDbContext db, CancellationToken cancellationToken);

internal sealed class AppliedSnapshotStore(ReeveDbContext db, IChangeLog changeLog, TimeProvider time)
{
    public async Task<AppliedSnapshotHead?> ReadHeadAsync(string feature, CancellationToken cancellationToken = default)
    {
        var head = await db.AppliedSnapshotHeads.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Feature == feature, cancellationToken).ConfigureAwait(false);
        return head is null ? null : await ToHeadAsync(head, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AppliedSnapshotHead>> ReadHeadsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.AppliedSnapshotHeads.AsNoTracking().OrderBy(row => row.Feature).ToListAsync(cancellationToken).ConfigureAwait(false);
        var heads = new List<AppliedSnapshotHead>(rows.Count);
        foreach (var row in rows) heads.Add(await ToHeadAsync(row, cancellationToken).ConfigureAwait(false));
        return heads;
    }

    public Task<AppliedSnapshotVersionRecord?> ReadVersionAsync(string feature, int version, CancellationToken cancellationToken = default) =>
        db.AppliedSnapshotVersions.AsNoTracking()
            .Where(row => row.Feature == feature && row.Version == version)
            .Select(row => new AppliedSnapshotVersionRecord(row.Feature, row.Version, row.Sha, row.Document, row.CreatedAtUtc, row.SupersededAtUtc))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task ClearRefusalAsync(
        string feature, AppliedSnapshotTransactionFactory? begin = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await (begin ?? BeginPlainAsync)(db, cancellationToken).ConfigureAwait(false);
        await db.AppliedSnapshotHeads.Where(h => h.Feature == feature)
            .ExecuteUpdateAsync(set => set
                .SetProperty(h => h.PendingSha, (string?)null)
                .SetProperty(h => h.PendingCode, (string?)null)
                .SetProperty(h => h.PendingReason, (string?)null)
                .SetProperty(h => h.PendingSinceUtc, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AppliedSnapshotVersionRecord>> ListVersionsAsync(string feature, CancellationToken cancellationToken = default) =>
        await db.AppliedSnapshotVersions.AsNoTracking()
            .Where(version => version.Feature == feature)
            .OrderBy(version => version.Version)
            .Select(version => new AppliedSnapshotVersionRecord(
                version.Feature, version.Version, version.Sha, version.Document, version.CreatedAtUtc, version.SupersededAtUtc))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<AppliedSnapshotActivation> ActivateAsync(
        AppliedSnapshotCandidate candidate, AppliedSnapshotTransactionFactory? begin = null, CancellationToken cancellationToken = default,
        AppliedSnapshotEvaluatedHead? evaluated = null)
    {
        await using var transaction = await (begin ?? BeginPlainAsync)(db, cancellationToken).ConfigureAwait(false);
        var head = await LockHeadAsync(candidate.Feature, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();

        if (evaluated is not null && (head.ActiveVersion != evaluated.ActiveVersion || head.ReleasedAtUtc != evaluated.ReleasedAt))
            return new AppliedSnapshotActivation(AppliedSnapshotActivationKind.HeadChanged, head.ActiveVersion ?? 0);

        if (head.ActiveVersion is { } active)
        {
            var activeSha = await ShaOfAsync(candidate.Feature, active, cancellationToken).ConfigureAwait(false);
            if (string.Equals(activeSha, candidate.Sha, StringComparison.Ordinal))
                return new AppliedSnapshotActivation(AppliedSnapshotActivationKind.AlreadyActive, active);

            await db.AppliedSnapshotVersions
                .Where(version => version.Feature == candidate.Feature && version.Version == active)
                .ExecuteUpdateAsync(set => set.SetProperty(version => version.SupersededAtUtc, now), cancellationToken).ConfigureAwait(false);
        }

        var next = head.LastVersion + 1;
        var row = new AppliedSnapshotVersionEntity
        {
            Feature = candidate.Feature,
            Version = next,
            Sha = candidate.Sha,
            Document = candidate.Document,
            CreatedAtUtc = now,
        };
        db.AppliedSnapshotVersions.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            db.Entry(row).State = EntityState.Detached;
        }

        await db.AppliedSnapshotHeads.Where(h => h.Feature == candidate.Feature)
            .ExecuteUpdateAsync(set => set
                .SetProperty(h => h.ActiveVersion, (int?)next)
                .SetProperty(h => h.LastVersion, next)
                .SetProperty(h => h.PendingSha, (string?)null)
                .SetProperty(h => h.PendingCode, (string?)null)
                .SetProperty(h => h.PendingReason, (string?)null)
                .SetProperty(h => h.PendingSinceUtc, (DateTimeOffset?)null)
                .SetProperty(h => h.EffectsError, (string?)null)
                .SetProperty(h => h.EffectsFailingSinceUtc, (DateTimeOffset?)null)
                .SetProperty(h => h.ReleasedBy, (string?)null)
                .SetProperty(h => h.ReleasedAtUtc, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
        await changeLog.AppendAsync(transaction.Transaction, [new ChangeEntry(AppliedSnapshotReconciler.Type, candidate.Feature)], cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new AppliedSnapshotActivation(AppliedSnapshotActivationKind.Activated, next);
    }

    public async Task<AppliedSnapshotHead> RecordRefusalAsync(
        string feature, string sha, string code, string reason,
        AppliedSnapshotTransactionFactory? begin = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await (begin ?? BeginPlainAsync)(db, cancellationToken).ConfigureAwait(false);
        var head = await LockHeadAsync(feature, cancellationToken).ConfigureAwait(false);
        var activeSha = head.ActiveVersion is { } active ? await ShaOfAsync(feature, active, cancellationToken).ConfigureAwait(false) : null;
        if (string.Equals(sha, activeSha, StringComparison.Ordinal))
            throw new InvalidOperationException($"The declaration {sha} of '{feature}' is the active one and cannot be recorded as pending.");
        var sameRefusal = string.Equals(head.PendingSha, sha, StringComparison.Ordinal) && head.PendingSinceUtc is not null;
        if (sameRefusal && string.Equals(head.PendingCode, code, StringComparison.Ordinal) && string.Equals(head.PendingReason, reason, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToHead(head, activeSha);
        }

        var since = sameRefusal ? head.PendingSinceUtc : time.GetUtcNow();
        await db.AppliedSnapshotHeads.Where(h => h.Feature == feature)
            .ExecuteUpdateAsync(set => set
                .SetProperty(h => h.PendingSha, (string?)sha)
                .SetProperty(h => h.PendingCode, (string?)code)
                .SetProperty(h => h.PendingReason, (string?)reason)
                .SetProperty(h => h.PendingSinceUtc, (DateTimeOffset?)since), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToHead(head, activeSha) with { PendingSha = sha, PendingCode = code, PendingReason = reason, PendingSince = since };
    }

    public async Task RecordEffectsFailureAsync(
        string feature, int version, string error,
        AppliedSnapshotTransactionFactory? begin = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await (begin ?? BeginPlainAsync)(db, cancellationToken).ConfigureAwait(false);
        var head = await LockHeadAsync(feature, cancellationToken).ConfigureAwait(false);
        if (head.ActiveVersion == version)
        {
            var since = head.EffectsFailingSinceUtc ?? time.GetUtcNow();
            await db.AppliedSnapshotHeads.Where(h => h.Feature == feature)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(h => h.EffectsError, (string?)error)
                    .SetProperty(h => h.EffectsFailingSinceUtc, (DateTimeOffset?)since), cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task HintAsync(string feature, CancellationToken cancellationToken = default)
    {
        await using var transaction = await BeginPlainAsync(db, cancellationToken).ConfigureAwait(false);
        await changeLog.AppendAsync(transaction.Transaction, [new ChangeEntry(AppliedSnapshotReconciler.Type, feature)], cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkEffectsDoneAsync(
        string feature, int version, AppliedSnapshotTransactionFactory? begin = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await (begin ?? BeginPlainAsync)(db, cancellationToken).ConfigureAwait(false);
        await db.AppliedSnapshotHeads.Where(h => h.Feature == feature && h.ActiveVersion == version)
            .ExecuteUpdateAsync(set => set
                .SetProperty(h => h.EffectsDoneVersion, (int?)version)
                .SetProperty(h => h.EffectsError, (string?)null)
                .SetProperty(h => h.EffectsFailingSinceUtc, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<AppliedSnapshotHeadEntity> LockHeadAsync(string feature, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO core.applied_snapshot_heads (feature) VALUES ({feature}) ON CONFLICT (feature) DO NOTHING", cancellationToken)
            .ConfigureAwait(false);
        var locked = await db.AppliedSnapshotHeads
            .FromSql($"SELECT * FROM core.applied_snapshot_heads WHERE feature = {feature} FOR UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return locked.Single();
    }

    private Task<string> ShaOfAsync(string feature, int version, CancellationToken cancellationToken) =>
        db.AppliedSnapshotVersions.AsNoTracking()
            .Where(row => row.Feature == feature && row.Version == version)
            .Select(row => row.Sha)
            .SingleAsync(cancellationToken);

    private async Task<AppliedSnapshotHead> ToHeadAsync(AppliedSnapshotHeadEntity head, CancellationToken cancellationToken) =>
        ToHead(head, head.ActiveVersion is { } active ? await ShaOfAsync(head.Feature, active, cancellationToken).ConfigureAwait(false) : null);

    private static AppliedSnapshotHead ToHead(AppliedSnapshotHeadEntity head, string? activeSha) => new(
        head.Feature, head.ActiveVersion, activeSha, head.LastVersion, head.PendingSha, head.PendingCode, head.PendingReason,
        head.PendingSinceUtc, head.EffectsDoneVersion, head.EffectsError, head.EffectsFailingSinceUtc, head.ReleasedBy, head.ReleasedAtUtc);

    private static async Task<IAppliedSnapshotTransaction> BeginPlainAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        new PlainTransaction(await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));

    private sealed class PlainTransaction(IDbContextTransaction inner) : IAppliedSnapshotTransaction
    {
        public DbTransaction Transaction { get; } = inner.GetDbTransaction();

        public Task CommitAsync(CancellationToken cancellationToken) => inner.CommitAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
