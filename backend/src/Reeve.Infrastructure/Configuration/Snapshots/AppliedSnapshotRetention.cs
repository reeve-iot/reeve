using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal static class AppliedSnapshotRetention
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    public static async Task<int> RunOnceAsync(ReeveDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now - Keep;
        return await db.AppliedSnapshotVersions
            .Where(version => version.SupersededAtUtc != null && version.SupersededAtUtc < cutoff
                && !db.AppliedSnapshotHeads.Any(head => head.Feature == version.Feature && head.ActiveVersion == version.Version))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed partial class AppliedSnapshotRetentionJob(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<AppliedSnapshotRetentionJob> logger) : IOwnedJob
{
    public const string Key = "applied-snapshot-retention";

    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    public static EligibilityFilter Eligibility => SafeModeCapability.NotInSafeMode;

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                await RunOnceAsync(context, stop).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        try
        {
            context.EnsureOwner();
            await using var scope = scopeFactory.CreateAsyncScope();
            var deleted = await AppliedSnapshotRetention.RunOnceAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), time.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            if (deleted > 0) LogVersionsDeleted(logger, deleted);
        }
        catch (Exception exception) when (exception is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Applied snapshot retention failed ({ExceptionType}); the next pass tries again.", exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied snapshot retention deleted {Count} superseded versions.")]
    private static partial void LogVersionsDeleted(ILogger logger, int count);
}
