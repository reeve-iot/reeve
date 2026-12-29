using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperGrainResetInterceptor(
    Func<ILiveHelperValues> values, ILogger<HelperGrainResetInterceptor> logger) : AfterCommitInterceptor<Guid[]>
{
    private readonly ConditionalWeakTable<DbContext, HashSet<Guid>> pending = [];

    protected override void Collect(DbContext? context)
    {
        if (context is not ReeveDbContext db || !TracksHelper(db.ChangeTracker))
        {
            return;
        }

        foreach (var entry in db.ChangeTracker.Entries<Helper>())
        {
            if (LosesItsGrain(entry))
            {
                pending.GetOrCreateValue(db).Add(entry.Entity.Id);
            }
        }
    }

    protected override Guid[] Settle(DbContext? context)
    {
        if (context is null || !pending.TryGetValue(context, out var helpers))
        {
            return [];
        }

        pending.Remove(context);
        return [.. helpers];
    }

    protected override async Task CommittedAsync(Guid[] helperIds)
    {
        if (helperIds.Length == 0)
        {
            return;
        }

        try
        {
            await values().ResetAsync(helperIds);
        }
        catch (Exception exception)
        {
            LogResetFailed(logger, exception, helperIds.Length);
        }
    }

    private static bool TracksHelper(ChangeTracker tracker)
    {
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            return tracker.Entries<Helper>().Any();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detect;
        }
    }

    private static bool LosesItsGrain(EntityEntry<Helper> entry) => entry.State switch
    {
        EntityState.Deleted => true,
        EntityState.Modified => entry.Property(helper => helper.Type).IsModified
            || entry.Property(helper => helper.ResultType).IsModified
            || entry.Property(helper => helper.ConfigJson).IsModified,
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The change is stored, but {Count} helper grain(s) could not be reset.")]
    private static partial void LogResetFailed(ILogger logger, Exception exception, int count);
}
