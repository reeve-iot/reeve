using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class TestPoolRows
{
    public const string DefaultPoolId = "default";

    public static void AddDefault(ReeveDbContext db, params string[] placing)
    {
        if (!db.PluginPools.AsNoTracking().Any(pool => pool.Id == DefaultPoolId))
        {
            var pool = new PluginPool(DefaultPoolId, "Default", "hash", DateTimeOffset.UnixEpoch);
            pool.MakeDefault();
            db.PluginPools.Add(pool);
        }

        var placed = db.PluginPoolAssignments.AsNoTracking().Select(assignment => assignment.PluginTypeId).ToHashSet(StringComparer.Ordinal);
        foreach (var typeId in placing.Where(typeId => !placed.Contains(typeId)))
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, DefaultPoolId, DateTimeOffset.UnixEpoch));
        }

        db.SaveChanges();
    }
}
