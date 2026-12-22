using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstallLocks
{
    internal static readonly TimeSpan InstallLockPollInterval = TimeSpan.FromMilliseconds(250);

    internal static string InstallLockKey(Guid repositoryId, string pluginTypeId)
        => $"plugin-install:{repositoryId:N}:{pluginTypeId}";

    internal static Task<PluginInstance?> OldestInstanceAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
        => PluginInstanceQueries.OldestInstanceAsync(db, pluginTypeId, cancellationToken);
}
