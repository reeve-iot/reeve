using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class UnsavedWork
{
    private readonly HashSet<object> carried = new(ReferenceEqualityComparer.Instance);

    private UnsavedWork()
    {
    }

    internal static UnsavedWork Mark(ReeveDbContext db)
    {
        var mark = new UnsavedWork();
        foreach (var entry in db.ChangeTracker.Entries().Where(HasPendingChange))
        {
            mark.carried.Add(entry.Entity);
        }

        return mark;
    }

    internal void DiscardSince(ReeveDbContext db, params object[] keep)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(HasPendingChange).ToList())
        {
            if (!carried.Contains(entry.Entity) && !keep.Any(kept => ReferenceEquals(kept, entry.Entity)))
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static bool HasPendingChange(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted;
}
