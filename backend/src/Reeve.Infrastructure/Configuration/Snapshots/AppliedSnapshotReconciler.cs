using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public sealed class AppliedSnapshotReconciler(
    ReconcileDbContextFactory contexts,
    IEnumerable<IAppliedSnapshotLoader> loaders,
    AppliedSnapshotIssues issues,
    ILogger<AppliedSnapshotReconciler> logger,
    AppliedSnapshotBudget? budget = null,
    TimeProvider? time = null,
    AppliedSnapshotSignal? signal = null) : IReconciler
{
    public const string Type = "applied_snapshot";

    private readonly IReadOnlyList<IAppliedSnapshotLoader> loaders = loaders.ToArray();

    private readonly Dictionary<string, int> notified = new(StringComparer.Ordinal);

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        signal?.Poke();
        using var db = contexts.Create(context);
        return ResultOf(await InstallActiveAsync(db, loaders, budget ?? AppliedSnapshotBudget.Default, time ?? TimeProvider.System, logger, cancellationToken)
            .ConfigureAwait(false));
    }

    internal static async Task<AppliedSnapshotState> InstallActiveAsync(
        ReeveDbContext db, IReadOnlyList<IAppliedSnapshotLoader> loaders, AppliedSnapshotBudget budget, TimeProvider time, ILogger logger,
        CancellationToken cancellationToken)
    {
        var features = loaders.Select(loader => loader.Feature).ToArray();
        var active = await db.AppliedSnapshotHeads.AsNoTracking()
            .Where(head => head.ActiveVersion != null && features.Contains(head.Feature))
            .Join(db.AppliedSnapshotVersions.AsNoTracking(),
                head => new { head.Feature, Version = head.ActiveVersion!.Value },
                version => new { version.Feature, version.Version },
                (head, version) => version)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var released = await db.AppliedSnapshotHeads.AsNoTracking()
            .Where(head => head.ActiveVersion == null && head.ReleasedAtUtc != null && features.Contains(head.Feature))
            .Select(head => new { head.Feature, ReleasedAt = head.ReleasedAtUtc!.Value })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        using var deadline = new CancellationTokenSource(budget.Resolution, time);
        var loads = loaders
            .Select(loader => (Loader: loader, Row: active.FirstOrDefault(version => string.Equals(version.Feature, loader.Feature, StringComparison.Ordinal))))
            .Where(item => item.Row is not null)
            .Select(item => LoadAsync(item.Loader, item.Row!, logger, deadline.Token, cancellationToken)).ToArray();
        var installed = new Dictionary<string, InstalledSnapshot>(StringComparer.Ordinal);
        foreach (var load in await Task.WhenAll(loads).ConfigureAwait(false))
            installed[load.Feature] = load;

        return new AppliedSnapshotState(installed)
        {
            Released = released.ToDictionary(head => head.Feature, head => head.ReleasedAt, StringComparer.Ordinal),
        };
    }

    internal ReconcileResult ResultOf(AppliedSnapshotState state) => new(state)
    {
        Deferred = async (generation, cancellationToken) =>
        {
            if (generation.TryActivate(Type, () => Report(state)))
                await NotifyAsync(state, cancellationToken).ConfigureAwait(false);
        },
    };

    private async Task NotifyAsync(AppliedSnapshotState state, CancellationToken cancellationToken)
    {
        foreach (var installed in state.Features.Values.Where(item => item.Record is not null))
        {
            var loader = loaders.FirstOrDefault(item => string.Equals(item.Feature, installed.Feature, StringComparison.Ordinal));
            if (loader is null) continue;
            lock (notified)
            {
                if (notified.TryGetValue(installed.Feature, out var version) && version == installed.Version) continue;
            }

            try
            {
                await loader.ChangedAsync(installed, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError("The change hook of {Feature} failed ({ExceptionType}).", installed.Feature, exception.GetType().Name);
                continue;
            }

            lock (notified) notified[installed.Feature] = installed.Version;
        }
    }

    private static async Task<InstalledSnapshot> LoadAsync(
        IAppliedSnapshotLoader loader, AppliedSnapshotVersionEntity row, ILogger logger, CancellationToken deadline, CancellationToken cancellationToken)
    {
        try
        {
            return await loader.LoadAsync(row.Version, row.Sha, row.Document, deadline, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError("The active snapshot of {Feature} could not be installed ({ExceptionType}).", loader.Feature, exception.GetType().Name);
            return new InstalledSnapshot(loader.Feature, row.Version, row.Sha, null, [], "The snapshot could not be installed");
        }
    }

    private void Report(AppliedSnapshotState state)
    {
        foreach (var loader in loaders)
        {
            if (state.Features.TryGetValue(loader.Feature, out var installed))
            {
                issues.Set(loader.Feature, AppliedSnapshotIssueSource.Installed, ReasonOf(installed));
                continue;
            }

            issues.Set(loader.Feature, AppliedSnapshotIssueSource.Installed, null);
            issues.Set(loader.Feature, AppliedSnapshotIssueSource.Unmanage, null);
        }
    }

    internal static string? ReasonOf(InstalledSnapshot installed)
    {
        if (installed.Problem is { } problem) return $"The active snapshot is not served: {problem}.";
        if (installed.Unresolved.Count == 0) return null;
        var references = installed.Unresolved.Select(item => $"{item.Field} ({item.Reference})").ToArray();
        return $"The active snapshot is not served: cannot resolve {ManagedSections.Summarise(references)}.";
    }
}
