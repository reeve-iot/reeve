using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class PluginInstanceDeletingRows
{
    public const string Holder = "holder";

    public static async Task MarkDeletingAsync(ReeveDbContext db, Guid instanceId, DateTimeOffset now, string? cause = null)
    {
        var writer = new PluginInstanceLifecycleWriter(db, Substitute.For<Reeve.Cluster.IChangeLog>());
        await writer.BeginDeletingAsync(instanceId, Holder, now, CancellationToken.None);
        if (cause is not null)
            await writer.RecordDeletionCauseAsync(instanceId, cause, Holder, now, CancellationToken.None);
        db.ChangeTracker.Clear();
    }
}
