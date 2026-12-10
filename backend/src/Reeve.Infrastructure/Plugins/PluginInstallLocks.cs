using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallLocks(
    ReeveDbContext db,
    IClusterMutexProvider lockProvider,
    ILogger<PluginRepositoryService> logger,
    PluginsOptions options)
{
    internal static readonly TimeSpan InstallLockPollInterval = TimeSpan.FromMilliseconds(250);

    private const int MaxInstallIdentityRekeys = 3;

    private const string UnresolvedIdentityKeyPart = "*unresolved*";

    internal static string InstallLockKey(Guid repositoryId, string? pluginTypeId)
        => $"plugin-install:{repositoryId:N}:{(string.IsNullOrWhiteSpace(pluginTypeId) ? UnresolvedIdentityKeyPart : pluginTypeId.Trim().ToLowerInvariant())}";

    internal static string UpdateStartLockKey(string pluginTypeId)
        => $"plugin-update-start:{pluginTypeId.Trim().ToLowerInvariant()}";

    internal static string NormalizePluginTypeId(string pluginTypeId)
        => pluginTypeId.Trim().ToLowerInvariant();

    internal static Task<PluginInstance?> OldestInstanceAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        var key = NormalizePluginTypeId(pluginTypeId);
        return db.PluginInstances.AsNoTracking()
            .Where(i => i.PluginTypeId.Trim().ToLower() == key && i.DeletingSinceUtc == null)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    internal static TimeSpan InstallLockWaitFor(bool isAutoUpdate, int configuredSeconds)
        => isAutoUpdate ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, configuredSeconds));

    internal async Task<IClusterMutex> AcquireInstallLockAsync(
        Guid repositoryId, string version, bool isAutoUpdate, CancellationToken cancellationToken)
    {
        var identity = await ResolveInstallPluginTypeIdAsync(repositoryId, version, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            var handle = await AcquireIdentityKeyAsync(repositoryId, identity, isAutoUpdate, cancellationToken);
            string? underLock;
            try
            {
                underLock = await ResolveInstallPluginTypeIdAsync(repositoryId, version, cancellationToken);
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }

            if (InstallLockKey(repositoryId, identity) == InstallLockKey(repositoryId, underLock))
            {
                return handle;
            }

            await handle.DisposeAsync();
            if (attempt >= MaxInstallIdentityRekeys)
            {
                throw new PluginInstallFailedException(
                    PluginRepositoryService.InstallInProgressReason,
                    $"Release '{version}' is being re-synced and changed identity while acquiring its install lock. Nothing was changed — try again.");
            }

            identity = underLock;
        }
    }

    private Task<IClusterMutex> AcquireIdentityKeyAsync(
        Guid repositoryId, string? pluginTypeId, bool isAutoUpdate, CancellationToken cancellationToken)
        => AcquireKeyAsync(
            InstallLockKey(repositoryId, pluginTypeId), isAutoUpdate,
            $"Another install of '{pluginTypeId ?? "this release"}' is already running. Nothing was changed — try again once it finishes.",
            cancellationToken);

    internal async Task<IClusterMutex> HoldUpdateStartAsync(
        string pluginTypeId, Guid instanceId, bool isAutoUpdate, CancellationToken cancellationToken)
    {
        var held = await AcquireKeyAsync(
            UpdateStartLockKey(pluginTypeId), isAutoUpdate,
            $"An update of '{pluginTypeId}' is being started, or one of its instances is being deleted. The permission grant was saved; no update was started — try again once that finishes.",
            cancellationToken);
        try
        {
            if (await db.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId, cancellationToken))
            {
                return held;
            }
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }

        await held.DisposeAsync();
        throw new PluginInstallFailedException(
            PluginRepositoryService.InstanceDeletedReason,
            $"Plugin instance '{instanceId}' was deleted while its update was being prepared. The permission grant was saved; no update was started.");
    }

    private async Task<IClusterMutex> AcquireKeyAsync(
        string lockKey, bool isAutoUpdate, string refusal, CancellationToken cancellationToken)
    {
        var budget = InstallLockWaitFor(isAutoUpdate, options.InstallLockWaitSeconds);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            IClusterMutex? handle = null;
            try
            {
                handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Plugin install: acquiring {LockKey} faulted; retrying inside the budget.", lockKey);
            }

            if (handle is not null)
            {
                return handle;
            }

            if (elapsed.Elapsed >= budget)
            {
                logger.LogWarning("Plugin install: {LockKey} stayed held for {Budget}; refusing.", lockKey, budget);
                throw new PluginInstallFailedException(PluginRepositoryService.InstallInProgressReason, refusal);
            }

            await Task.Delay(InstallLockPollInterval, cancellationToken);
        }
    }

    private async Task<string?> ResolveInstallPluginTypeIdAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null)
        {
            return null;
        }

        await db.Entry(release).ReloadAsync(cancellationToken);

        try
        {
            var pluginTypeId = PluginReleaseManifest.ParseManifest(release.ManifestJson, logger).PluginTypeId;
            return string.IsNullOrWhiteSpace(pluginTypeId) ? null : pluginTypeId;
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }
}
