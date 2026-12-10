using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeLiveStateHealer(
    Func<bool> linkActive,
    bool clustered,
    IMatterBridgeSessionChannel sessionChannel,
    IMatterBridgeLiveStateReader liveStateReader,
    MatterBridgeStateDelivery delivery,
    Func<TimeProvider> time,
    ILogger logger)
{
    private readonly SemaphoreSlim healGate = new(1, 1);
    private int forcedHealPending;
    private int healPending;
    private long lastForcedPassTicks;
    private bool sessionObserved;
    private Guid? lastObservedSessionId;
    private Guid? pendingSessionId;
    private int completedHealPassCount;

    private sealed record SessionObservation(Guid? SessionId, bool Settled, bool Forced, bool Proceed);

    private readonly record struct PassOutcome(int Sent, int Failed)
    {
        internal bool AllSendsFailed => Failed > 0 && Sent == 0;
    }

    internal int CompletedHealPassCount => Volatile.Read(ref completedHealPassCount);

    internal void StartForcedResyncClock() =>
        Interlocked.CompareExchange(ref lastForcedPassTicks, time().GetUtcNow().UtcTicks, 0);

    internal bool ForcedResyncDue(TimeSpan interval) =>
        time().GetUtcNow().UtcTicks - Volatile.Read(ref lastForcedPassTicks) >= interval.Ticks;

    internal async Task WaitForIdleAsync()
    {
        await healGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        healGate.Release();
    }

    internal async Task HealAsync(bool force, CancellationToken ct)
    {
        if (!linkActive() || ct.IsCancellationRequested) return;
        if (!await TryEnterAsync(force, ct).ConfigureAwait(false)) return;

        var runForcedPass = force;
        while (true)
        {
            await RunPassAsync(runForcedPass, ct).ConfigureAwait(false);

            var forcedPending = Interlocked.Exchange(ref forcedHealPending, 0) != 0;
            var pending = Interlocked.Exchange(ref healPending, 0) != 0;
            runForcedPass = forcedPending;
            if ((!forcedPending && !pending) || !linkActive()) return;
            if (!await TryEnterAsync(forcedPending, ct).ConfigureAwait(false)) return;
        }
    }

    private async Task<bool> TryEnterAsync(bool forced, CancellationToken ct)
    {
        bool entered;
        try { entered = await healGate.WaitAsync(0, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        if (entered) return true;
        if (forced) Interlocked.Exchange(ref forcedHealPending, 1);
        else Interlocked.Exchange(ref healPending, 1);
        return false;
    }

    private async Task RunPassAsync(bool forced, CancellationToken ct)
    {
        try
        {
            var session = clustered
                ? await ObserveSessionAsync(forced, ct).ConfigureAwait(false)
                : new SessionObservation(null, Settled: true, forced, Proceed: true);
            var outcome = session.Proceed ? await SendChangedStatesAsync(session.Forced, ct).ConfigureAwait(false) : default;

            if (clustered && session.Settled && !outcome.AllSendsFailed)
            {
                sessionObserved = true;
                lastObservedSessionId = session.SessionId;
                pendingSessionId = null;
            }
            if (session.Forced && !outcome.AllSendsFailed) Volatile.Write(ref lastForcedPassTicks, time().GetUtcNow().UtcTicks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning(ex, "Matter bridge live-state heal failed; the next pass retries."); }
        finally
        {
            healGate.Release();
            Interlocked.Increment(ref completedHealPassCount);
        }
    }

    private async Task<SessionObservation> ObserveSessionAsync(bool forced, CancellationToken ct)
    {
        var settled = true;
        var sessionId = await sessionChannel.GetBridgeSessionIdAsync(ct).ConfigureAwait(false);
        if (sessionObserved && sessionId is not null && sessionId != lastObservedSessionId && !forced)
        {
            if (sessionId == pendingSessionId)
            {
                delivery.ResetContentDedupBaseline();
                forced = true;
            }
            else
            {
                pendingSessionId = sessionId;
                settled = false;
            }
        }
        return new SessionObservation(sessionId, settled, forced, forced || sessionId is not null);
    }

    private async Task<PassOutcome> SendChangedStatesAsync(bool forced, CancellationToken ct)
    {
        var ids = delivery.ExposedDeviceIds();
        if (ids.Length == 0) return default;

        var probes = forced
            ? null
            : await liveStateReader.ProbeAsync(ids, ct).ConfigureAwait(false);
        var candidates = forced ? [.. ids] : ChangedSince(ids, probes);
        if (candidates.Count == 0) return default;

        var states = await liveStateReader.ReadAsync(candidates, ct).ConfigureAwait(false);
        return await SendAsync(candidates, states, probes, ct).ConfigureAwait(false);
    }

    private List<Guid> ChangedSince(Guid[] ids, IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>? probes)
    {
        var candidates = new List<Guid>();
        foreach (var id in ids)
        {
            if (probes is null || !probes.TryGetValue(id, out var probe)) continue;
            if (delivery.IsKnownUnprojectable(id, probe)) continue;
            if (!delivery.HoldsProbe(id, probe)) candidates.Add(id);
        }
        return candidates;
    }

    private async Task<PassOutcome> SendAsync(
        List<Guid> candidates,
        IReadOnlyDictionary<Guid, MatterBridgeLiveState> states,
        IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>? probes,
        CancellationToken ct)
    {
        var sent = 0;
        var failed = 0;
        foreach (var id in candidates)
        {
            if (states.TryGetValue(id, out var state))
            {
                delivery.ForgetUnprojectable(id);
                if (await delivery.HandleLiveStateAsync(state, ct).ConfigureAwait(false)) sent++;
                else failed++;
            }
            else if (probes is not null && probes.TryGetValue(id, out var probe))
            {
                delivery.RememberUnprojectable(id, probe);
            }
        }
        return new PassOutcome(sent, failed);
    }
}
