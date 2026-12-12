using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Workloads.PluginRoll;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstallActivator
{
    Task<ActivationOutcome> EnsureLocalAndActivateAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken);

    Task<ActivationOutcome> EnsureLocalAndActivateAsync(
        PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken);
}

public interface IPluginInstallApplier
{
    Task<ActivationOutcome> ApplyInstallAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken);
}

public interface IPluginInstallPublisher
{
    Task PublishAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken);
}

public sealed partial class PluginInstallBroadcaster : IPluginInstallPublisher, IPluginInstallApplier, IPluginTypeApplier, IDisposable
{
    private const string CancelledBeforeActivationDetail = "cancelled before the activation ran";

    private readonly IReplicaIdentity _replicaIdentity;
    private readonly IClusterMutexProvider _lockProvider;
    private readonly IPluginInstallActivator _activator;
    private readonly IWasmRegistryReconciler? _reconciler;
    private readonly IPluginInstalledArtifactDeleter? _artifactDeleter;
    private readonly SemaphoreSlim _orphanSweepGate = new(1, 1);
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILogger<PluginInstallBroadcaster> _logger;
    private readonly IClusterBus _clusterBus;

    private readonly PluginRegistry? _pluginRegistry;

    private readonly InstalledPluginManifestCache? _manifestCache;
    private readonly PluginRuntimeRecords _runtimeRecords;
    private readonly Lazy<PluginRollTurnRunner>? _turnRunner;
    private readonly PluginsOptions? _pluginsOptions;
    private readonly IPluginInstallGate _installGate;
    private readonly PluginTypeActivationGate _activationGate;
    private readonly Repairs.IAlertSubscriberWithdrawal? _alertSubscribers;
    private readonly NativeBlockRetirements? _blockRetirements;
    private readonly Pools.Pooled.IPooledTypeRelease? _pooledTypeRelease;
    internal IPluginInstallGate InstallGate => _installGate;
    private IDisposable? _installSubscription;

    internal PluginInstallBroadcaster(
        IReplicaIdentity replicaIdentity,
        IClusterMutexProvider lockProvider,
        IPluginInstallActivator activator,
        ILogger<PluginInstallBroadcaster> logger,
        IClusterBus clusterBus,
        PluginTypeActivationGate activationGate,
        PluginRuntimeRecords runtimeRecords,
        IPluginInstallGate installGate,
        IWasmRegistryReconciler? reconciler = null,
        IPluginInstalledArtifactDeleter? artifactDeleter = null,
        IServiceScopeFactory? scopeFactory = null,
        PluginRegistry? pluginRegistry = null,
        InstalledPluginManifestCache? manifestCache = null,
        Lazy<PluginRollTurnRunner>? turnRunner = null,
        IOptions<PluginsOptions>? pluginsOptions = null,
        Repairs.IAlertSubscriberWithdrawal? alertSubscribers = null,
        NativeBlockRetirements? blockRetirements = null,
        Pools.Pooled.IPooledTypeRelease? pooledTypeRelease = null)
    {
        ArgumentNullException.ThrowIfNull(replicaIdentity);
        ArgumentNullException.ThrowIfNull(lockProvider);
        ArgumentNullException.ThrowIfNull(activator);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clusterBus);
        ArgumentNullException.ThrowIfNull(activationGate);
        ArgumentNullException.ThrowIfNull(runtimeRecords);
        ArgumentNullException.ThrowIfNull(installGate);
        _activationGate = activationGate;
        _runtimeRecords = runtimeRecords;
        _turnRunner = turnRunner;
        _replicaIdentity = replicaIdentity;
        _lockProvider = lockProvider;
        _activator = activator;
        _reconciler = reconciler;
        _artifactDeleter = artifactDeleter;
        _scopeFactory = scopeFactory;
        _clusterBus = clusterBus;
        _installGate = installGate;
        _pluginRegistry = pluginRegistry;
        _manifestCache = manifestCache;
        _pluginsOptions = pluginsOptions?.Value;
        _alertSubscribers = alertSubscribers;
        _blockRetirements = blockRetirements;
        _pooledTypeRelease = pooledTypeRelease;
        _logger = logger;

        _installSubscription = clusterBus.Subscribe<PluginInstallEvent>(
            ClusterChannels.PluginInstall,
            (evt, ct) => ProcessMessageAsync(evt, ct));
    }

    private Task<bool> BootFinishedAsync(CancellationToken cancellationToken) =>
        _runtimeRecords.WaitForBootAsync(cancellationToken);

    public async Task PublishAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
    {
        _runtimeRecords.NoteTargetableMayHaveChanged();
        await _clusterBus.PublishAsync(ClusterChannels.PluginInstall, installEvent, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task ProcessMessageAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
    {
        if (string.Equals(installEvent.OriginReplicaId, _replicaIdentity.ReplicaId, StringComparison.Ordinal))
            return;

        if (installEvent.TargetReplicaId is not null)
        {
            if (_turnRunner is null)
            {
                _logger.LogWarning(
                    "Plugin install broadcaster: no turn runner is wired; dropping the turn of '{PluginTypeId}' {Version} for {TargetReplicaId}.",
                    installEvent.PluginTypeId, installEvent.Version, installEvent.TargetReplicaId);
                return;
            }

            await _turnRunner.Value.RunAsync(installEvent).ConfigureAwait(false);
            return;
        }

        _logger.LogWarning(
            "Plugin install broadcaster: ignoring an untargeted install event of '{PluginTypeId}' {Version}; installs reach this replica through the plugin_type generation.",
            installEvent.PluginTypeId, installEvent.Version);
    }

    public async Task<ActivationOutcome> ApplyInstallAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
    {
        var target = installEvent.Version;
        try
        {
            if (!await BootFinishedAsync(cancellationToken).ConfigureAwait(false))
                return ActivationOutcome.Ran(target, [], "stopping before boot finished", stopping: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _runtimeRecords.IsStopping)
        {
            return ActivationOutcome.Ran(target, [], CancelledBeforeActivationDetail, _runtimeRecords.IsStopping);
        }

        return await RunUnderInstallLockAsync(
            installEvent, ct => _activator.EnsureLocalAndActivateAsync(installEvent, ct), cancellationToken).ConfigureAwait(false);
    }

    async Task<ActivationOutcome> IPluginTypeApplier.ApplyInstallAsync(
        PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken)
    {
        var target = installEvent.Version;
        try
        {
            if (!await BootFinishedAsync(cancellationToken).ConfigureAwait(false))
                return ActivationOutcome.Ran(target, [], "stopping before boot finished", stopping: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _runtimeRecords.IsStopping)
        {
            return ActivationOutcome.Ran(target, [], CancelledBeforeActivationDetail, _runtimeRecords.IsStopping);
        }

        return await RunUnderInstallLockCoreAsync(
            installEvent, ct => _activator.EnsureLocalAndActivateAsync(installEvent, commit, ct), cancellationToken).ConfigureAwait(false);
    }

    internal async Task<ActivationOutcome> RunUnderInstallLockAsync(
        PluginInstallEvent installEvent, Func<CancellationToken, Task<ActivationOutcome>> body, CancellationToken cancellationToken)
    {
        IDisposable exclusive;
        try
        {
            exclusive = await _activationGate.EnterAsync(installEvent.PluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _runtimeRecords.IsStopping)
        {
            return ActivationOutcome.Ran(
                installEvent.Version, [], CancelledBeforeActivationDetail, _runtimeRecords.IsStopping);
        }

        using (exclusive)
        {
            return await RunUnderInstallLockCoreAsync(installEvent, body, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<ActivationOutcome> RunUnderInstallLockCoreAsync(
        PluginInstallEvent installEvent, Func<CancellationToken, Task<ActivationOutcome>> body, CancellationToken cancellationToken)
    {
        var lockKey = $"plugin-install-broadcast:{_replicaIdentity.ReplicaId}:{installEvent.RepositoryId.Trim().ToLowerInvariant()}:{installEvent.PluginTypeId}";
        var target = installEvent.Version;
        IClusterMutex? handle = null;
        try
        {
            handle = await _lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            if (handle is null)
            {
                LogInstallLockHeldSkipping(_logger, lockKey);
                return ActivationOutcome.NotRun(target, DidNotRunReason.Busy, "another worker holds the install's lock");
            }

            if (!await InstalledRecordNamesEventVersionAsync(installEvent, cancellationToken).ConfigureAwait(false))
                return ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "the installation record does not name this version");

            using var inFlightInstall = await _installGate.EnterAsync(installEvent.PluginTypeId, cancellationToken)
                .ConfigureAwait(false);

            if (!await InstalledRecordNamesEventVersionAsync(installEvent, cancellationToken).ConfigureAwait(false))
                return ActivationOutcome.NotRun(target, DidNotRunReason.Declined, "the installation record does not name this version");

            if (handle.Lost.IsCancellationRequested)
                return ActivationOutcome.NotRun(target, DidNotRunReason.Busy, "the install's lock was lost before the activation");

            var outcome = await body(cancellationToken);

            _manifestCache?.Invalidate();
            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _runtimeRecords.IsStopping)
        {
            return ActivationOutcome.Ran(target, [], CancelledBeforeActivationDetail, _runtimeRecords.IsStopping);
        }
        catch (Exception ex) when (handle is null)
        {
            _logger.LogWarning(ex, "Plugin install broadcaster: the lock {LockKey} could not be taken.", lockKey);
            return ActivationOutcome.Ran(target, [], $"the install's lock could not be taken: {ex.Message}", _runtimeRecords.IsStopping);
        }
        finally
        {
            if (handle is not null)
            {
                try
                {
                    await handle.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Plugin install broadcaster: releasing {LockKey} threw.", lockKey);
                }
            }
        }
    }

    private async Task<bool> InstalledRecordNamesEventVersionAsync(
        PluginInstallEvent installEvent, CancellationToken cancellationToken)
    {
        if (_scopeFactory is null)
            return true;

        PluginInstallation? record;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var records = scope.ServiceProvider.GetRequiredService<IPluginInstallationRecords>();
            var rows = await records.ReadAllAsync(cancellationToken).ConfigureAwait(false);
            record = PluginInstallationPrecedence.Pick(rows, installEvent.PluginTypeId);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(
                ex,
                "Plugin install broadcaster: could not read the installed-plugin records while applying a peer install of '{PluginTypeId}' {Version}; declining it here.",
                installEvent.PluginTypeId, installEvent.Version);
            return false;
        }

        if (record is null)
        {
            LogPeerInstallDeclinedNoRecord(_logger, installEvent.PluginTypeId, installEvent.Version);
            return false;
        }

        if (!string.Equals(record.InstalledVersion?.Trim(), installEvent.Version?.Trim(), StringComparison.Ordinal))
        {
            LogPeerInstallDeclinedVersionMismatch(
                _logger,
                installEvent.PluginTypeId,
                record.InstalledVersion,
                installEvent.Version);
            return false;
        }

        return true;
    }

    private async Task<bool> RemoveOrphanedTypeAsync(
        string typeId, DateTimeOffset uninstalledUtc, Func<string, bool> stillUninstalled, CancellationToken cancellationToken)
    {
        using var exclusive = await _activationGate.EnterAsync(typeId, cancellationToken).ConfigureAwait(false);
        if (!stillUninstalled(typeId))
            return false;

        var retry = false;
        var lockKey = $"plugin-uninstall-broadcast:{_replicaIdentity.ReplicaId}:{typeId}";
        IClusterMutex? handle = null;
        IDisposable? localGate = null;
        try
        {
            handle = await _lockProvider.TryAcquireAsync(lockKey, cancellationToken).ConfigureAwait(false);
            if (handle is null)
            {
                return true;
            }

            localGate = await _installGate.TryEnterSweepAsync(typeId, cancellationToken).ConfigureAwait(false);
            if (localGate is null)
            {
                LogUninstallRemovalDeferred(_logger, typeId);
                return true;
            }

            if (!await ConfirmedUninstallUnchangedAsync(typeId, uninstalledUtc, cancellationToken).ConfigureAwait(false))
                return false;

            if (handle.Lost.IsCancellationRequested)
            {
                return true;
            }

            var deleted = _artifactDeleter!.TryDeleteInstalledArtifactsBefore(typeId, uninstalledUtc);
            if (deleted < 0)
            {
                _logger.LogWarning(
                    "Plugin uninstall: '{PluginTypeId}' stays registered on this replica because an artifact directory is newer than its uninstall; remove it from the install root by hand and restart this replica.",
                    typeId);
                return false;
            }

            await ForgetUninstalledTypeAsync(typeId).ConfigureAwait(false);
            LogPluginUninstallRemovedUninstalledType(_logger, typeId, deleted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            retry = true;
            _logger.LogWarning(ex, "Plugin uninstall: failed to remove uninstalled type '{PluginTypeId}'; trying again later.", typeId);
        }
        finally
        {
            localGate?.Dispose();
            if (handle is not null)
            {
                try { await handle.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Plugin uninstall: releasing lock for '{PluginTypeId}' failed.", typeId); }
            }
        }

        return retry;
    }

    private async Task<bool> ConfirmedUninstallUnchangedAsync(string typeId, DateTimeOffset uninstalledUtc, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory!.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IPluginUninstallTombstoneReader>();
        var currentUninstalledUtc = await reader.FindConfirmedUninstallAsync(typeId, cancellationToken)
            .ConfigureAwait(false);
        return currentUninstalledUtc is not null && currentUninstalledUtc == uninstalledUtc;
    }

    private async Task ForgetUninstalledTypeAsync(string typeId)
    {
        if (_reconciler?.Evict(typeId) != true)
        {
            _pluginRegistry?.Unregister(typeId);
            _pluginRegistry?.ClearInstanceless(typeId);
            _pooledTypeRelease?.Release(typeId);
            _blockRetirements?.Begin(typeId);
        }
        _runtimeRecords.ForgetPartSwaps(typeId);
        if (_alertSubscribers is not null)
            await _alertSubscribers.WithdrawOwnedAsync(typeId).ConfigureAwait(false);
        _manifestCache?.Invalidate();
        _runtimeRecords.NoteTargetableMayHaveChanged();
    }

    public async Task<bool> ReconcileOrphanedTypesAsync(
        IReadOnlyDictionary<string, DateTimeOffset> confirmedUninstalls, Func<string, bool> stillUninstalled, CancellationToken cancellationToken)
    {
        if (_scopeFactory is null || _artifactDeleter is null || _pluginsOptions is null
            || !await BootFinishedAsync(cancellationToken).ConfigureAwait(false))
            return false;

        var root = PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(_pluginsOptions);
        if (root is null)
        {
            WarnRemovalImpossible(confirmedUninstalls);
            return false;
        }

        var retry = false;
        await _orphanSweepGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifests = _manifestCache?.ScanInstallRoot(root) ?? InstalledPluginManifest.ScanInstallRoot(root);
            var candidates = manifests
                .Where(manifest => IsLoadedFromInstallRoot(manifest) && !PlatformOwnedPluginInstance.IsPlatformOwned(manifest.PluginTypeId))
                .Select(manifest => manifest.PluginTypeId.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var typeId in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!confirmedUninstalls.TryGetValue(typeId, out var uninstalledUtc))
                    continue;

                if (await RemoveOrphanedTypeAsync(typeId, uninstalledUtc, stillUninstalled, cancellationToken).ConfigureAwait(false))
                    retry = true;
            }
        }
        finally
        {
            _orphanSweepGate.Release();
        }

        return retry;
    }

    private bool IsLoadedFromInstallRoot(InstalledPluginManifest manifest) =>
        _pluginRegistry?.IsLoadedFromDirectory(manifest.PluginTypeId, manifest.DirectoryPath) == true
        || _reconciler?.IsRegisteredFromDirectory(manifest.PluginTypeId, manifest.DirectoryPath) == true
        || (_pluginRegistry is { } registry && !PluginRegistry.BuiltInInstancelessPluginTypeIds.Contains(manifest.PluginTypeId)
            && registry.IsInstanceless(manifest.PluginTypeId));

    private void WarnRemovalImpossible(IReadOnlyDictionary<string, DateTimeOffset> confirmedUninstalls)
    {
        var stillHere = confirmedUninstalls.Keys
            .Where(typeId => _pluginRegistry?.IsLoaded(typeId) == true || _pluginRegistry?.IsInstanceless(typeId) == true)
            .ToList();
        if (stillHere.Count > 0)
        {
            _logger.LogWarning(
                "Plugin uninstall: {PluginTypeIds} stay registered on this replica because this replica has no install root of its own to remove them from; remove their artifact directories by hand and restart it.",
                string.Join(", ", stillHere));
        }
    }

    public void Dispose() => _installSubscription?.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install broadcaster: another worker holds {LockKey}; skipping.")]
    private static partial void LogInstallLockHeldSkipping(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install broadcaster: no installation record accounts for plugin type '{PluginTypeId}'; declining the peer install of {Version}. The type was most likely uninstalled while this event was queued.")]
    private static partial void LogPeerInstallDeclinedNoRecord(ILogger logger, string pluginTypeId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install broadcaster: the installation record for plugin type '{PluginTypeId}' names version {RecordedVersion}, not the peer install's {Version}; declining it rather than downgrading this replica alone.")]
    private static partial void LogPeerInstallDeclinedVersionMismatch(ILogger logger, string pluginTypeId, string? recordedVersion, string? version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: deferring the removal of '{PluginTypeId}' while a local install or prune holds it.")]
    private static partial void LogUninstallRemovalDeferred(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: removed uninstalled type '{PluginTypeId}' and {DirectoryCount} artifact directory/directories.")]
    private static partial void LogPluginUninstallRemovedUninstalledType(ILogger logger, string pluginTypeId, int directoryCount);
}
