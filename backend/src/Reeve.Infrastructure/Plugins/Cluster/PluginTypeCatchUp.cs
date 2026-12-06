using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginTypeCatchUp
{
    Task RunAsync(IGeneration generation, CancellationToken superseded);
}

internal interface IPluginTypeUpdateProbe
{
    Task<bool> HasOpenUpdateAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class ScopedPluginTypeUpdateProbe(IServiceScopeFactory scopes) : IPluginTypeUpdateProbe
{
    public async Task<bool> HasOpenUpdateAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IActivePluginUpdates>()
            .ForTypeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false) is not null;
    }
}

internal sealed partial class PluginTypeCatchUp(
    IClusterGenerations generations,
    PluginRegistry registry,
    PluginRuntimeRecords runtimeRecords,
    ISafeModeState safeMode,
    IPluginTypeApplier applier,
    IPluginTypeUpdateProbe updateProbe,
    PluginTypeActivationGate activationGate,
    IPluginVersionPruner versionPruner,
    IReplicaIdentity replicaIdentity,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginTypeCatchUp> logger,
    IHostApplicationLifetime lifetime) : IPluginTypeCatchUp
{
    public const string AggregateType = "plugin_type";

    public async Task RunAsync(IGeneration generation, CancellationToken superseded)
    {
        if (safeMode.IsActive)
        {
            LogPluginTypeCatchUpSafeMode(logger, generation.Head);
            return;
        }

        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;

            var state = generation.Get<PluginTypeState>(AggregateType);
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var installed = state.Types.Values.Count(entry => entry.IsInstalled);
                var uninstalled = state.Types.Values.Count(entry => !entry.IsInstalled);
                LogPluginTypeCatchUpWalking(logger, generation.Head, installed, uninstalled);
            }
            await DeferredWorkRetry.RunAsync(attempt => WalkAsync(generation, state, attempt, superseded), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsInterrupted(superseded))
        {
        }
    }

    private async Task<bool> WalkAsync(IGeneration generation, PluginTypeState state, int attempt, CancellationToken superseded)
    {
        var retry = false;
        foreach (var (key, entry) in state.Types)
        {
            if (superseded.IsCancellationRequested)
                return false;
            if (!entry.IsInstalled)
                continue;
            if (!NeedsApply(entry))
            {
                LogPluginTypeCatchUpNothingToApply(logger, entry.TypeId, entry.InstalledVersion);
                continue;
            }

            try
            {
                if (await updateProbe.HasOpenUpdateAsync(entry.TypeId, superseded).ConfigureAwait(false))
                {
                    LogPluginTypeCatchUpOpenUpdate(logger, entry.TypeId);
                    retry = true;
                    continue;
                }

                retry |= await ApplyEntryAsync(generation, key, entry, attempt, superseded).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && IsInterrupted(superseded)))
            {
                retry = true;
                logger.LogWarning(ex, "Plugin type catch-up: applying '{PluginTypeId}' {Version} failed; trying again later.", entry.TypeId, entry.InstalledVersion);
            }
        }

        if (superseded.IsCancellationRequested)
            return false;

        var confirmed = state.Types.Values
            .Where(entry => !entry.IsInstalled)
            .ToDictionary(entry => entry.TypeId, entry => entry.UninstalledUtc!.Value, StringComparer.OrdinalIgnoreCase);
        if (confirmed.Count > 0)
        {
            try
            {
                retry |= await applier.ReconcileOrphanedTypesAsync(
                    confirmed, typeId => IsStillTheSameEntry(PluginTypeState.Fold(typeId), state), superseded).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && IsInterrupted(superseded)))
            {
                retry = true;
                logger.LogWarning(ex, "Plugin type catch-up: removing the uninstalled types failed; trying again later.");
            }

            runtimeRecords.NoteTargetableMayHaveChanged();
        }

        return retry;
    }

    private bool IsInterrupted(CancellationToken superseded) =>
        superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested;

    private bool NeedsApply(PluginTypeEntry entry) =>
        !PlatformOwnedPluginInstance.IsPlatformOwned(entry.TypeId) && !IsRegisteredAt(entry);

    private bool IsRegisteredAt(PluginTypeEntry entry)
    {
        var version = entry.InstalledVersion!.Trim();
        return string.Equals(registry.FindRegistered(entry.TypeId)?.Version?.Trim(), version, StringComparison.Ordinal)
            || registry.IsInstanceless(entry.TypeId, version);
    }

    private async Task<bool> ApplyEntryAsync(IGeneration generation, string key, PluginTypeEntry entry, int attempt, CancellationToken superseded)
    {
        using var exclusive = await activationGate.EnterAsync(entry.TypeId, superseded).ConfigureAwait(false);

        if (!KeyUnchanged(key, entry) || IsRegisteredAt(entry))
        {
            LogPluginTypeCatchUpChangedWhileWaiting(logger, entry.TypeId, entry.InstalledVersion);
            return false;
        }

        LogPluginTypeCatchUpApplying(logger, entry.TypeId, entry.InstalledVersion, attempt + 1);

        var replaced = PluginVersionRetention.ReplacedVersion(() => runtimeRecords.Read(entry.TypeId), entry.InstalledVersion!);
        var installEvent = new PluginInstallEvent(
            entry.RepositoryId!.Value.ToString("D"), entry.TypeId, entry.InstalledVersion!, Kind: string.Empty, replicaIdentity.ReplicaId);

        using var timeout = new CancellationTokenSource(DeferredWorkRetry.Grown(options.Value.TypeCatchUpTimeout, options.Value, attempt), timeProvider);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, timeout.Token);
        var commitRan = false;
        var committed = false;
        var outcome = await applier.ApplyInstallAsync(
            installEvent,
            write =>
            {
                var written = DeferredActivation.ActivateKey<PluginTypeState, PluginTypeEntry>(
                    generations, generation, AggregateType, state => state.Types.GetValueOrDefault(key), entry, _ => write());
                if (!commitRan)
                {
                    commitRan = true;
                    committed = written;
                }

                if (written)
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                return written;
            },
            bound.Token).ConfigureAwait(false);

        try
        {
            if (committed && replaced is not null && outcome is { Verdict: ActivationVerdict.Succeeded, DidNotRun: null })
            {
                await versionPruner.PruneAsync(
                    entry.RepositoryId.Value, entry.TypeId, entry.InstalledVersion!, replaced, lifetime.ApplicationStopping).ConfigureAwait(false);
            }

            return Report(entry, outcome, commitRan, committed);
        }
        finally
        {
            runtimeRecords.NoteTargetableMayHaveChanged();
        }
    }

    private bool Report(PluginTypeEntry entry, ActivationOutcome outcome, bool commitRan, bool committed)
    {
        if (commitRan)
        {
            if (!committed)
            {
                LogPluginTypeCatchUpSuperseded(logger, entry.TypeId, entry.InstalledVersion);
            }
            else if (outcome is { Verdict: { } verdict, Calls.Count: > 0 } && verdict != ActivationVerdict.Succeeded)
            {
                logger.LogWarning(
                    "Plugin type catch-up: '{PluginTypeId}' {Version} is not active on this replica ({Reason}); check the instance's health on this replica.",
                    entry.TypeId, entry.InstalledVersion, outcome.Reason);
            }

            return false;
        }

        if (lifetime.ApplicationStopping.IsCancellationRequested)
            return false;

        var retry = outcome.DidNotRun is not null
            || !outcome.Calls.Any(call => call is { Kind: CallKind.Registration, Result: CallResult.Failed { RepeatsOnBoot: true } });
        var level = outcome.DidNotRun is DidNotRunReason.Declined ? LogLevel.Information : LogLevel.Warning;
        if (logger.IsEnabled(level))
        {
            logger.Log(
                level,
                "Plugin type catch-up: '{PluginTypeId}' {Version} was not applied on this replica ({Reason}); {Next}.",
                entry.TypeId, entry.InstalledVersion, outcome.Reason ?? outcome.DidNotRun?.ToString(),
                retry ? "trying again later" : "it stays as it is until the next plugin_type change");
        }
        return retry;
    }

    private bool KeyUnchanged(string key, PluginTypeEntry entry) =>
        generations.Current is { } current
        && ReferenceEquals(current.Get<PluginTypeState>(AggregateType).Types.GetValueOrDefault(key), entry);

    private bool IsStillTheSameEntry(string key, PluginTypeState built) =>
        generations.Current is { } current
        && built.Types.TryGetValue(key, out var mine)
        && ReferenceEquals(current.Get<PluginTypeState>(AggregateType).Types.GetValueOrDefault(key), mine);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: safe mode is active, so generation head {Head} is not applied.")]
    private static partial void LogPluginTypeCatchUpSafeMode(ILogger logger, long head);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: walking the generation at head {Head}: {Installed} installed, {Uninstalled} uninstalled type(s).")]
    private static partial void LogPluginTypeCatchUpWalking(ILogger logger, long head, int installed, int uninstalled);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: '{PluginTypeId}' {Version} needs nothing here: it is registered at that version or owned by the platform.")]
    private static partial void LogPluginTypeCatchUpNothingToApply(ILogger logger, string pluginTypeId, string? version);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: '{PluginTypeId}' has an open update; the walk looks again after the wait.")]
    private static partial void LogPluginTypeCatchUpOpenUpdate(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: '{PluginTypeId}' {Version} changed or registered while it waited for the activation gate; nothing to apply.")]
    private static partial void LogPluginTypeCatchUpChangedWhileWaiting(ILogger logger, string pluginTypeId, string? version);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: applying '{PluginTypeId}' {Version} (attempt {Attempt}).")]
    private static partial void LogPluginTypeCatchUpApplying(ILogger logger, string pluginTypeId, string? version, int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin type catch-up: '{PluginTypeId}' {Version} was superseded before it committed.")]
    private static partial void LogPluginTypeCatchUpSuperseded(ILogger logger, string pluginTypeId, string? version);
}
