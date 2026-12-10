using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Integrations;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeCommissioning(
    Func<bool> linkActive,
    IServiceScopeFactory scopeFactory,
    ISystemClock systemClock,
    IMatterBridgeSessionChannel sessionChannel,
    MatterBridgeLinkSender sender,
    CancellationTokenSource linkStop,
    Func<TimeProvider> time,
    ILogger logger)
{
    private const int DefaultCommissioningReplyTimeoutMs = 5000;

    private readonly SemaphoreSlim commissioningProjectionLock = new(1, 1);
    private readonly SemaphoreSlim fabricProjectionLock = new(1, 1);
    private MatterBridgeCommissioningState? lastPersistedCommissioningState;
    private MatterBridgeFabricList? lastPersistedFabricList;
    private bool hasPersistedCommissioningState;
    private bool hasPersistedFabricList;

    private int commissioningReplyTimeoutMs = DefaultCommissioningReplyTimeoutMs;
    private readonly object commissioningWaitersLock = new();
    private readonly List<CommissioningWaiter> commissioningWaiters = new();
    private readonly object fabricListWaitersLock = new();
    private readonly List<FabricListWaiter> fabricListWaiters = new();

    private sealed record CommissioningWaiter(
        Func<MatterBridgeCommissioningState, bool> Predicate,
        TaskCompletionSource<MatterBridgeCommissioningState> Completion);

    private sealed record FabricListWaiter(
        Func<MatterBridgeFabricList, bool> Predicate,
        TaskCompletionSource<MatterBridgeFabricList> Completion);

    internal MatterBridgeCommissioningState? LastCommissioningState { get; private set; }

    internal MatterBridgeFabricList? LastFabricList { get; private set; }

    internal void SetCommissioningReplyTimeoutForTest(int milliseconds) => commissioningReplyTimeoutMs = milliseconds;

    internal async Task OnCommissioningFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadCommissioningState(envelope) is not { IsSuccess: true, Payload: { } state }) return;

        LastCommissioningState = state;
        await commissioningProjectionLock.WaitAsync(linkStop.Token).ConfigureAwait(false);
        try
        {
            if ((!hasPersistedCommissioningState || lastPersistedCommissioningState != state)
                && await PersistProjectionAsync(MatterBridgeWellKnownIds.CommissioningProjectionKey, state).ConfigureAwait(false))
            {
                lastPersistedCommissioningState = state;
                hasPersistedCommissioningState = true;
            }
        }
        finally { commissioningProjectionLock.Release(); }
        SignalCommissioningWaiters(state);
    }

    internal async Task OnFabricListFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadFabricList(envelope) is not { IsSuccess: true, Payload: { } list }) return;

        LastFabricList = list;
        await fabricProjectionLock.WaitAsync(linkStop.Token).ConfigureAwait(false);
        try
        {
            if ((!hasPersistedFabricList || !FabricListsEqual(lastPersistedFabricList!, list))
                && await PersistProjectionAsync(MatterBridgeWellKnownIds.FabricListProjectionKey, list).ConfigureAwait(false))
            {
                lastPersistedFabricList = list;
                hasPersistedFabricList = true;
            }
        }
        finally { fabricProjectionLock.Release(); }
        SignalFabricListWaiters(list);
    }

    internal void OnFabricEventFrame(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadFabricEvent(envelope) is { IsSuccess: true, Payload: { } evt })
        {
            LogFabricChanged(logger, evt.Change, evt.Fabric.FabricIndex, evt.Fabric.RootVendorId);
        }
    }

    internal void PushFabricList(MatterBridgeFabricList list)
    {
        LastFabricList = list;
        SignalFabricListWaiters(list);
    }

    internal void PushCommissioningState(MatterBridgeCommissioningState state)
    {
        LastCommissioningState = state;
        SignalCommissioningWaiters(state);
    }

    private async Task<bool> PersistProjectionAsync<T>(string settingKey, T value)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<IIntegrationSettingsStore>();
            await settings
                .SaveValueAsync(MatterBridgeWellKnownIds.SettingsKey, settingKey, value, systemClock.UtcNow, linkStop.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LogProjectionCacheFailed(logger, ex, settingKey);
            return false;
        }
    }

    private static bool FabricListsEqual(MatterBridgeFabricList left, MatterBridgeFabricList right) =>
        (left.Fabrics ?? []).SequenceEqual(right.Fabrics ?? []);

    internal async Task RemoveFabricAsync(int fabricIndex, CancellationToken ct)
    {
        if (!linkActive() || await sessionChannel.GetBridgeSessionIdAsync(ct).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException("The Matter bridge has no live session.");
        }

        var completion = new TaskCompletionSource<MatterBridgeFabricList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = new FabricListWaiter(list => list.Fabrics.All(f => f.FabricIndex != fabricIndex), completion);
        lock (fabricListWaitersLock)
        {
            fabricListWaiters.Add(waiter);
        }

        var request = new MatterBridgeCommissioningRequest("remove-fabric", fabricIndex);
        try
        {
            await sender.SendRequiredCommandAsync(
                MatterBridgeCommandKinds.CommissioningRequest,
                MatterBridgeSessionFrames.CreateCommissioningRequestCommand(request),
                request, ct).ConfigureAwait(false);

            await AwaitConfirmationAsync(completion, "remove-fabric", ct).ConfigureAwait(false);
        }
        finally
        {
            lock (fabricListWaitersLock)
            {
                fabricListWaiters.Remove(waiter);
            }
        }
    }

    internal Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct) =>
        RequestAndAwaitStateAsync(
            new MatterBridgeCommissioningRequest("open-window"),
            static state => state.WindowOpen && !string.IsNullOrEmpty(state.QrCodePayload),
            "open-window",
            ct);

    internal Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct)
    {
        var beforeCode = LastCommissioningState?.QrCodePayload;
        return RequestAndAwaitStateAsync(
            new MatterBridgeCommissioningRequest("rotate"),
            state => state.WindowOpen
                && !string.IsNullOrEmpty(state.QrCodePayload)
                && !string.Equals(state.QrCodePayload, beforeCode, StringComparison.Ordinal),
            "rotate",
            ct);
    }

    private async Task<MatterBridgeCommissioningState?> RequestAndAwaitStateAsync(
        MatterBridgeCommissioningRequest request,
        Func<MatterBridgeCommissioningState, bool> predicate,
        string actionName,
        CancellationToken ct)
    {
        if (!linkActive())
        {
            throw new InvalidOperationException("The Matter bridge has no live session.");
        }

        var completion = new TaskCompletionSource<MatterBridgeCommissioningState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = new CommissioningWaiter(predicate, completion);
        lock (commissioningWaitersLock)
        {
            commissioningWaiters.Add(waiter);
        }

        try
        {
            await sender.SendRequiredCommandAsync(
                MatterBridgeCommandKinds.CommissioningRequest,
                MatterBridgeSessionFrames.CreateCommissioningRequestCommand(request),
                request, ct).ConfigureAwait(false);

            return await AwaitConfirmationAsync(completion, actionName, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (commissioningWaitersLock)
            {
                commissioningWaiters.Remove(waiter);
            }
        }
    }

    private async Task<T> AwaitConfirmationAsync<T>(
        TaskCompletionSource<T> completion,
        string actionName,
        CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(commissioningReplyTimeoutMs), time());
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var delay = Task.Delay(Timeout.Infinite, timeoutCts.Token);

        var winner = await Task.WhenAny(completion.Task, delay).ConfigureAwait(false);
        if (winner == completion.Task && completion.Task.IsCompletedSuccessfully)
        {
            return completion.Task.Result;
        }
        ct.ThrowIfCancellationRequested();

        logger.LogWarning(
            "Matter bridge '{Action}' was not confirmed within {TimeoutMs}ms (at {Now:O}); reporting it as unconfirmed.",
            actionName, commissioningReplyTimeoutMs, systemClock.UtcNow);
        throw new MatterBridgeCommandUnconfirmedException(
            $"The Matter bridge did not confirm '{actionName}' within {commissioningReplyTimeoutMs} ms.");
    }

    private void SignalCommissioningWaiters(MatterBridgeCommissioningState state)
    {
        List<CommissioningWaiter>? matched;
        lock (commissioningWaitersLock)
        {
            matched = Matching(commissioningWaiters, waiter => waiter.Predicate(state));
        }
        foreach (var waiter in matched ?? [])
        {
            waiter.Completion.TrySetResult(state);
        }
    }

    private void SignalFabricListWaiters(MatterBridgeFabricList list)
    {
        List<FabricListWaiter>? matched;
        lock (fabricListWaitersLock)
        {
            matched = Matching(fabricListWaiters, waiter => waiter.Predicate(list));
        }
        foreach (var waiter in matched ?? [])
        {
            waiter.Completion.TrySetResult(list);
        }
    }

    private static List<TWaiter>? Matching<TWaiter>(List<TWaiter> waiters, Func<TWaiter, bool> predicate)
    {
        List<TWaiter>? matched = null;
        foreach (var waiter in waiters)
        {
            bool isMatch;
            try { isMatch = predicate(waiter); }
            catch { isMatch = false; }
            if (isMatch)
            {
                (matched ??= new()).Add(waiter);
            }
        }
        return matched;
    }

    internal void CancelPendingWaiters()
    {
        List<CommissioningWaiter> pending;
        lock (commissioningWaitersLock)
        {
            pending = commissioningWaiters.ToList();
            commissioningWaiters.Clear();
        }
        foreach (var waiter in pending)
        {
            waiter.Completion.TrySetCanceled();
        }

        List<FabricListWaiter> pendingFabricLists;
        lock (fabricListWaitersLock)
        {
            pendingFabricLists = fabricListWaiters.ToList();
            fabricListWaiters.Clear();
        }
        foreach (var waiter in pendingFabricLists)
        {
            waiter.Completion.TrySetCanceled();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge fabric {Change}: index {Index}, vendor 0x{Vendor:X4}.")]
    private static partial void LogFabricChanged(ILogger logger, string change, int index, int vendor);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not cache the Matter-bridge {Key} projection; other replicas will read a stale value.")]
    private static partial void LogProjectionCacheFailed(ILogger logger, Exception exception, string key);
}
