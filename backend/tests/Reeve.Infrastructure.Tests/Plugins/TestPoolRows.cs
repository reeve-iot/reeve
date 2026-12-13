using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class TestPoolRows
{
    public const string DefaultPoolId = "default";

    public static void AddDefault(ReeveDbContext db, params string[] placing)
    {
        var pool = new PluginPool(DefaultPoolId, "Default", "hash", DateTimeOffset.UnixEpoch);
        pool.MakeDefault();
        db.PluginPools.Add(pool);
        foreach (var typeId in placing)
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, DefaultPoolId, DateTimeOffset.UnixEpoch));
        }

        db.SaveChanges();
    }
}
