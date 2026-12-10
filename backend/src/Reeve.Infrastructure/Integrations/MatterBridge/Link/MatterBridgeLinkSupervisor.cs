using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using RunningLink = Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost.RunningLink;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeLinkSupervisor(
    IMatterBridgeLinkGate linkGate,
    IClusterGenerations generations,
    IClusterScopeAccessor scopes,
    Func<MatterBridgeLinkConfig, CancellationToken, Task<RunningLink>> buildLink,
    ILogger logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim reloadGate = new(1, 1);
    private string? lastStartFailure;
    private MatterBridgeOptions? failedStartOptions;
    private bool missingIdentityLogged;
    private int stopped;
    private int disposed;
    private RunningLink? link;

    internal RunningLink? Link => link;

    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

    internal bool TryMarkDisposed() => Interlocked.Exchange(ref disposed, 1) == 0;

    internal void MarkStopped() => Interlocked.Exchange(ref stopped, 1);

    internal void AttachForTest(RunningLink running) => link = running;

    internal async Task ReloadAsync(CancellationToken ct)
    {
        await reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ExitLinkAsync(ct).ConfigureAwait(false);
            if (linkGate.IsOwner && Volatile.Read(ref stopped) == 0)
            {
                await EnterLinkAsync(ct).ConfigureAwait(false);
            }
        }
        finally { reloadGate.Release(); }
    }

    internal async Task ReconcilePassAsync(bool ticked, CancellationToken ct)
    {
        await reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReconcileAsync(ticked, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Matter bridge failed to reconcile saved configuration.");
        }
        finally { reloadGate.Release(); }
    }

    private async Task ReconcileAsync(bool ticked, CancellationToken ct)
    {
        if (!linkGate.IsOwner)
        {
            ForgetStartFailure();
            await ExitIfLinkedAsync(ct).ConfigureAwait(false);
            return;
        }

        if (ReadLinkConfig() is not { } current)
        {
            return;
        }
        if (!linkGate.IsOwner)
        {
            await ExitIfLinkedAsync(ct).ConfigureAwait(false);
            return;
        }

        await ConvergeAsync(current, ticked, ct).ConfigureAwait(false);
    }

    private async Task ConvergeAsync(MatterBridgeLinkConfig current, bool ticked, CancellationToken ct)
    {
        var running = link;
        var enabled = current.Options.Enabled;
        if (!enabled)
        {
            ForgetStartFailure();
        }
        if (running is null)
        {
            if (enabled && (ticked || current.Options != failedStartOptions))
            {
                await EnterLinkAsync(ct, current).ConfigureAwait(false);
            }
            return;
        }
        if (!enabled || running.Options != current.Options || !running.GrantState.Matches(current.Grant))
        {
            await ExitLinkAsync(ct).ConfigureAwait(false);
            if (enabled && linkGate.IsOwner)
            {
                await EnterLinkAsync(ct, current).ConfigureAwait(false);
            }
        }
    }

    private void ForgetStartFailure()
    {
        lastStartFailure = null;
        failedStartOptions = null;
    }

    private async Task ExitIfLinkedAsync(CancellationToken ct)
    {
        if (link is not null)
        {
            await ExitLinkAsync(ct).ConfigureAwait(false);
        }
    }

    private MatterBridgeLinkConfig? ReadLinkConfig()
    {
        using (scopes.BeginBackground())
        {
            if (generations.TryPin() is not { } pinned) return null;
            return new MatterBridgeLinkConfig(
                pinned,
                pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type).Options,
                MatterBridgeLinkConfig.GrantKeyStateOf(pinned));
        }
    }

    internal async Task EnterLinkAsync(CancellationToken ct, MatterBridgeLinkConfig? loaded = null)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!MayEnter())
            {
                return;
            }

            var config = loaded ?? ReadLinkConfig();
            if (!IsStartable(config))
            {
                return;
            }

            var options = config.Options;
            failedStartOptions = options;
            var built = await buildLink(config, ct).ConfigureAwait(false);
            failedStartOptions = null;
            link = built;
            missingIdentityLogged = false;
            lastStartFailure = null;
            LogIntegrationStarted(logger, options.InstanceId, options.BridgeIdentityId);
        }
        catch (Exception ex)
        {
            LogStartFailure(ex, ct);
            await DiscardLinkAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool MayEnter() =>
        Volatile.Read(ref disposed) == 0
        && Volatile.Read(ref stopped) == 0
        && linkGate.IsOwner
        && link is null;

    private bool IsStartable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] MatterBridgeLinkConfig? config)
    {
        if (config is null)
        {
            logger.LogDebug("Matter bridge start is deferred: this replica does not serve yet; the next pass starts the link.");
            return false;
        }
        var options = config.Options;
        if (!options.Enabled)
        {
            missingIdentityLogged = false;
            logger.LogInformation("Matter bridge integration is not enabled in saved configuration; not starting.");
            return false;
        }
        if (options.BridgeIdentityId is null || options.BridgeIdentityId == Guid.Empty)
        {
            LogMissingIdentity();
            return false;
        }
        return true;
    }

    private void LogMissingIdentity()
    {
        if (!missingIdentityLogged)
        {
            logger.LogWarning("Matter bridge integration is enabled but has no BridgeIdentityId; not starting (nothing to act as).");
            missingIdentityLogged = true;
        }
        else
        {
            logger.LogDebug("Matter bridge remains stopped because its saved configuration has no BridgeIdentityId.");
        }
    }

    private void LogStartFailure(Exception ex, CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested)
        {
            logger.LogDebug("Matter bridge start was canceled during shutdown.");
            return;
        }

        var failure = $"{ex.GetType().FullName}: {ex.Message}";
        if (string.Equals(lastStartFailure, failure, StringComparison.Ordinal))
        {
            logger.LogDebug(ex, "Matter bridge start remains stopped after the same failure.");
        }
        else
        {
            logger.LogError(ex, "Failed to start the Matter bridge integration; it will remain stopped.");
            lastStartFailure = failure;
        }
    }

    private async Task DiscardLinkAsync()
    {
        if (link is not null)
        {
            try { await link.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Error tearing down the Matter bridge link."); }
            link = null;
        }
    }

    internal async Task ExitLinkAsync(CancellationToken ct)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lastStartFailure = null;
            if (link is null)
            {
                return;
            }

            var toDispose = link;
            link = null;
            try { await toDispose.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Error tearing down the Matter bridge link."); }
            logger.LogInformation("Matter bridge integration stopped.");
        }
        finally
        {
            gate.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge integration started (instance '{Instance}', identity {Identity}).")]
    private static partial void LogIntegrationStarted(ILogger logger, string instance, Guid? identity);
}
