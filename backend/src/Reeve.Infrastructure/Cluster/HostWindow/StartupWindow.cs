namespace Reeve.Infrastructure.Cluster.HostWindow;

public static class StartupWindow
{
    public static async Task RunAsync(
        IHostWindowCheck window, Func<Task>? migrateClusterLibrary, Func<Task>? migrateHostChain, CancellationToken cancellationToken = default)
    {
        await window.DecideAsync(cancellationToken).ConfigureAwait(false);
        if (migrateClusterLibrary is not null)
        {
            await migrateClusterLibrary().ConfigureAwait(false);
        }

        await window.RaiseFloorAsync(cancellationToken).ConfigureAwait(false);
        if (migrateHostChain is not null)
        {
            await migrateHostChain().ConfigureAwait(false);
        }
    }
}
