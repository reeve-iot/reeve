using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public interface IInstalledPluginTypeResolver
{
    Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken);

    TimeSpan CatchUpTimeout { get; }
}

internal sealed class InstalledPluginTypeResolver(
    PluginRegistry registry,
    IPluginInstallApplier installApplier,
    IPluginInstallationRecords installationRecords,
    IReplicaIdentity replicaIdentity,
    IOptionsMonitor<PluginsOptions> options,
    ILogger<InstalledPluginTypeResolver> logger,
    Runtime.PluginRuntimeRecords runtimeRecords,
    IPluginTypeUpdateProbe updateProbe,
    IConfigView<PluginTypeState>? typeStateView = null,
    TimeProvider? timeProvider = null) : IInstalledPluginTypeResolver, IDisposable
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource stopping = new();

    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> catchUps = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan CatchUpTimeout => options.CurrentValue.TypeCatchUpTimeout;

    public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var pinned = typeStateView?.TryGet();
        var entry = pinned?.Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        if (PluginTypeState.Uninstalled(entry))
            throw new PluginTypeNotFoundException(pluginTypeId);

        if (!await runtimeRecords.WaitForBootAsync(cancellationToken).ConfigureAwait(false))
            throw new PluginTypeNotLoadedException(pluginTypeId);

        if (FindOffered(pluginTypeId, entry) is { } loaded)
            return loaded;

        if (registry.IsLoaded(pluginTypeId.Trim())
            && PluginTypeState.Offers(entry, registry.FindRegistered(pluginTypeId)))
            throw new PluginTypeNotFoundException(pluginTypeId);

        if (await updateProbe.HasOpenUpdateAsync(pluginTypeId.Trim(), cancellationToken).ConfigureAwait(false))
            return registry.Find(pluginTypeId) ?? throw new PluginTypeNotLoadedException(pluginTypeId);

        var installation = await FindInstallationAsync(pluginTypeId, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginTypeNotFoundException(pluginTypeId);
        EnsureInstallationResolvable(pluginTypeId, entry, installation);

        using var timeout = new CancellationTokenSource(options.CurrentValue.TypeCatchUpTimeout, time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var catchUp = CatchUp(installation);
        var lastAttempt = time.GetTimestamp();
        return await AwaitCatchUpAsync(pluginTypeId, installation, catchUp, lastAttempt, deadline.Token, cancellationToken).ConfigureAwait(false);
    }

    private IPluginFactory? FindOffered(string pluginTypeId, PluginTypeEntry? entry) =>
        registry.Find(pluginTypeId) is { } loaded
        && PluginTypeState.Offers(entry, registry.FindRegistered(pluginTypeId))
            ? loaded
            : null;

    private IPluginFactory? FindRegisteredAt(string pluginTypeId, PluginInstallation installation) =>
        registry.Find(pluginTypeId) is { } found
        && PluginTypeState.RegisteredAt(registry.FindRegistered(pluginTypeId), installation.InstalledVersion)
            ? found
            : null;

    private void EnsureInstallationResolvable(string pluginTypeId, PluginTypeEntry? entry, PluginInstallation installation)
    {
        if (entry is not null && !string.Equals(installation.InstalledVersion, entry.InstalledVersion, StringComparison.Ordinal))
            throw new PluginTypeNotLoadedException(pluginTypeId);
        if (registry.IsInstanceless(pluginTypeId.Trim(), installation.InstalledVersion))
            throw new PluginTypeNotFoundException(pluginTypeId);

        if (runtimeRecords.SafeMode != Runtime.SafeModeCause.Off)
            throw PluginTypeNotLoadedException.InSafeMode(pluginTypeId);
    }

    private async Task<IPluginFactory> AwaitCatchUpAsync(
        string pluginTypeId,
        PluginInstallation installation,
        Task<bool> catchUp,
        long lastAttempt,
        CancellationToken deadlineToken,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                if (FindRegisteredAt(pluginTypeId, installation) is { } caughtUp)
                    return caughtUp;

                if (catchUp.IsCompletedSuccessfully && catchUp.Result)
                {
                    return FindRegisteredAt(pluginTypeId, installation)
                        ?? throw (registry.IsInstanceless(pluginTypeId.Trim(), installation.InstalledVersion)
                        ? new PluginTypeNotFoundException(pluginTypeId)
                        : new PluginTypeNotRunnableHereException(pluginTypeId));
                }

                if (catchUp.IsCompleted && time.GetElapsedTime(lastAttempt) >= RetryInterval)
                {
                    catchUp = CatchUp(installation);
                    lastAttempt = time.GetTimestamp();
                }

                await Task.Delay(PollInterval, time, deadlineToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Plugin type '{PluginTypeId}' is installed at {Version} but was not loaded on this replica within {Timeout}; answering not-loaded.",
                installation.PluginTypeId, installation.InstalledVersion, options.CurrentValue.TypeCatchUpTimeout);
            throw new PluginTypeNotLoadedException(pluginTypeId);
        }
    }

    public void Dispose() => stopping.Cancel();

    private Task<bool> CatchUp(PluginInstallation installation)
    {
        var key = installation.PluginTypeId.Trim();
        var entry = catchUps.GetOrAdd(key, _ => new Lazy<Task<bool>>(() => Task.Run(() => ApplyAsync(installation), CancellationToken.None)));
        var task = entry.Value;
        _ = task.ContinueWith(
            _ => catchUps.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, entry)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task<bool> ApplyAsync(PluginInstallation installation)
    {
        if (registry.IsLoaded(installation.PluginTypeId.Trim())
            && PluginTypeState.RegisteredAt(registry.FindRegistered(installation.PluginTypeId), installation.InstalledVersion))
            return true;

        var installEvent = new PluginInstallEvent(
            installation.RepositoryId.ToString("D"),
            installation.PluginTypeId,
            installation.InstalledVersion,
            Kind: string.Empty,
            replicaIdentity.ReplicaId);
        try
        {
            var outcome = await installApplier.ApplyInstallAsync(installEvent, stopping.Token).ConfigureAwait(false);
            return outcome.DidNotRun is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Catching up with the install of plugin type '{PluginTypeId}' {Version} on this replica failed.",
                installation.PluginTypeId, installation.InstalledVersion);
            return false;
        }
    }

    private async Task<PluginInstallation?> FindInstallationAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var rows = await installationRecords.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return PluginInstallationPrecedence.Pick(rows, pluginTypeId);
    }
}
