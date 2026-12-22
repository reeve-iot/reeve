using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using RunningLink = Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost.RunningLink;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeLinkSupervisor(
    IWorkloadSessionRegistry sessions,
    IApplicationWorkloadLocator workloads,
    MatterBridgeConfigViews views,
    Func<MatterBridgeConfig, CancellationToken, Task<RunningLink>> buildLink,
    TimeProvider timeProvider,
    ILogger logger)
{
    private static readonly TimeSpan FrameWait = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock changesLock = new();
    private readonly Queue<SessionChange> changes = new();
    private TaskCompletionSource? changesApplied = NewSignal();

    private WorkloadSessionInfo? bridgeSession;
    private Guid? linkSessionId;
    private volatile RunningLink? link;
    private string? lastStartFailure;
    private string? lastIdleReason;
    private MatterBridgeOptions? failedStartOptions;

    private readonly record struct SessionChange(bool Opened, WorkloadSessionInfo Session);

    internal RunningLink? Link => link;

    internal void SessionOpened(WorkloadSessionInfo session) => Record(new SessionChange(true, session));

    internal void SessionClosed(WorkloadSessionInfo session) => Record(new SessionChange(false, session));

    internal Task SessionChangesApplied
    {
        get { lock (changesLock) { return changesApplied?.Task ?? Task.CompletedTask; } }
    }

    internal async ValueTask<RunningLink?> LinkForFrameAsync(CancellationToken ct)
    {
        try
        {
            await SessionChangesApplied.WaitAsync(FrameWait, timeProvider, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { }

        return link;
    }

    internal void AttachForTest(RunningLink running, WorkloadSessionInfo session)
    {
        bridgeSession = session;
        linkSessionId = session.SessionId;
        link = running;
        ReportChangesApplied();
    }

    internal async Task ReconcilePassAsync(bool ticked, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ApplySessionChangesAsync(ct).ConfigureAwait(false);
            if (ticked)
            {
                await LocateBridgeAsync(ct).ConfigureAwait(false);
            }

            await ConvergeAsync(ticked, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Matter bridge failed to bring its link in line with the bridge's session and the saved configuration.");
        }
        finally
        {
            ReportChangesApplied();
            gate.Release();
        }
    }

    internal async Task StopAsync()
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ExitLinkAsync().ConfigureAwait(false);
        }
        finally
        {
            while (TryTakeChange(out _)) { }
            ReportChangesApplied();
            gate.Release();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Record(SessionChange change)
    {
        lock (changesLock)
        {
            changes.Enqueue(change);
            changesApplied ??= NewSignal();
        }
    }

    private bool TryTakeChange(out SessionChange change)
    {
        lock (changesLock)
        {
            return changes.TryDequeue(out change);
        }
    }

    private void ReportChangesApplied()
    {
        lock (changesLock)
        {
            if (changes.Count > 0) return;
            changesApplied?.TrySetResult();
            changesApplied = null;
        }
    }

    private async Task ApplySessionChangesAsync(CancellationToken ct)
    {
        while (TryTakeChange(out var change))
        {
            if (!change.Opened)
            {
                if (bridgeSession?.SessionId == change.Session.SessionId)
                {
                    bridgeSession = null;
                }
            }
            else if (await IsBridgeAsync(change.Session.InstanceId, ct).ConfigureAwait(false))
            {
                bridgeSession = change.Session;
                ForgetStartFailure();
            }
        }
    }

    private async Task<bool> IsBridgeAsync(Guid instanceId, CancellationToken ct)
    {
        try
        {
            return await workloads.IsCurrentAsync(
                instanceId, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Matter bridge could not read whether session of workload {InstanceId} is the bridge's; the next pass looks again.", instanceId);
            return false;
        }
    }

    private async Task LocateBridgeAsync(CancellationToken ct)
    {
        var bridge = await workloads.FindAsync(
            MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, ct).ConfigureAwait(false);
        var location = bridge is { } id ? await sessions.LocateAsync(id, ct).ConfigureAwait(false) : new AdapterSessionLocation.Nowhere();
        switch (location)
        {
            case AdapterSessionLocation.NotKnownYet:
            case AdapterSessionLocation.Here when bridgeSession?.InstanceId == bridge:
                break;
            case AdapterSessionLocation.Here:
                bridgeSession = await sessions.GetSessionAsync(bridge!.Value, ct).ConfigureAwait(false);
                break;
            default:
                bridgeSession = null;
                break;
        }
    }

    private async Task ConvergeAsync(bool ticked, CancellationToken ct)
    {
        var config = views.Read();
        if (link is { } running && (bridgeSession?.SessionId != linkSessionId || (config is not null && !IsBuiltFrom(running, config))))
        {
            await ExitLinkAsync().ConfigureAwait(false);
        }

        if (link is not null || bridgeSession is not { } session || !IsStartable(config))
        {
            return;
        }

        if (ticked || config.Options != failedStartOptions)
        {
            await EnterLinkAsync(config, session, ct).ConfigureAwait(false);
        }
    }

    private static bool IsBuiltFrom(RunningLink running, MatterBridgeConfig config) =>
        running.Options == config.Options && running.GrantState.Matches(config.Grant);

    private bool IsStartable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] MatterBridgeConfig? config)
    {
        if (config is null)
        {
            logger.LogDebug("Matter bridge start is deferred: this replica does not serve yet; the next pass starts the link.");
            return false;
        }

        if (!config.Options.Enabled)
        {
            ReportIdle(LogLevel.Information, "Matter bridge integration is not enabled in saved configuration; not starting.");
            return false;
        }

        if (config.Options.BridgeIdentityId is null || config.Options.BridgeIdentityId == Guid.Empty)
        {
            ReportIdle(LogLevel.Warning, "Matter bridge integration is enabled but has no BridgeIdentityId; not starting (nothing to act as).");
            return false;
        }

        return true;
    }

    private void ReportIdle(LogLevel level, string reason)
    {
        logger.Log(reason == lastIdleReason ? LogLevel.Debug : level, "{Reason}", reason);
        lastIdleReason = reason;
        lastStartFailure = null;
        failedStartOptions = null;
    }

    private void ForgetStartFailure()
    {
        lastStartFailure = null;
        lastIdleReason = null;
        failedStartOptions = null;
    }

    private async Task EnterLinkAsync(MatterBridgeConfig config, WorkloadSessionInfo session, CancellationToken ct)
    {
        failedStartOptions = config.Options;
        try
        {
            link = await buildLink(config, ct).ConfigureAwait(false);
            linkSessionId = session.SessionId;
            ForgetStartFailure();
            LogIntegrationStarted(logger, config.Options.InstanceId, config.Options.BridgeIdentityId);
        }
        catch (Exception ex)
        {
            LogStartFailure(ex, ct);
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

    private async Task ExitLinkAsync()
    {
        if (link is not { } stopping)
        {
            return;
        }

        link = null;
        linkSessionId = null;
        try { await stopping.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { logger.LogWarning(ex, "Error tearing down the Matter bridge link."); }
        logger.LogInformation("Matter bridge integration stopped.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge integration started (instance '{Instance}', identity {Identity}).")]
    private static partial void LogIntegrationStarted(ILogger logger, string instance, Guid? identity);
}
