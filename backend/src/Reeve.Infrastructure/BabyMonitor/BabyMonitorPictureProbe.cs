using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.BabyMonitor;

public interface IBabyMonitorPictureProbe { Task<BabyMonitorVerdict?> ProbeAsync(BabyMonitorCameraRoute route, bool withinWarmup, CancellationToken ct); }

public sealed partial class BabyMonitorPictureProbe(IServiceScopeFactory scopes, IPluginInstanceManager plugins, ISafeModeState safeMode,
    IOptions<CameraMediaOptions> media, IOptions<CameraMediaPlaneOptions> plane, TimeProvider time, ILogger<BabyMonitorPictureProbe> logger) : IBabyMonitorPictureProbe
{
    private static readonly TimeSpan StepBudget = TimeSpan.FromSeconds(5);
    private const int MaxSnapshotBytes = 4 * 1024 * 1024;

    private enum Step { Resolve, Negotiate, Snapshot }
    private readonly record struct Slot(Guid PluginInstanceId, string ExternalId, Step Step);
    private sealed class Call { public Task? Abandoned; public Slot AbandonedSlot; }

    private readonly Lock gate = new();
    private readonly HashSet<Slot> outstanding = [];

    public async Task<BabyMonitorVerdict?> ProbeAsync(BabyMonitorCameraRoute route, bool withinWarmup, CancellationToken ct)
    {
        if (plugins.GetPlugin(route.PluginInstanceId) is not { } plugin) return Absent(withinWarmup);
        var scope = scopes.CreateAsyncScope();
        var abandoned = new Call();
        try { return await ProbeInScopeAsync(scope.ServiceProvider, plugin, route, withinWarmup, abandoned, ct); }
        finally
        {
            if (abandoned.Abandoned is { } hung) _ = hung.ContinueWith(_ => { Release(abandoned.AbandonedSlot); return DisposeQuietlyAsync(scope); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            else await scope.DisposeAsync();
        }
    }

    private BabyMonitorVerdict? Absent(bool withinWarmup) => safeMode.IsActive || withinWarmup ? null : BabyMonitorVerdict.Failing;

    private async Task<bool> NotReachedAsync(IReevePlugin plugin, BabyMonitorCameraRoute route, Call abandoned, CancellationToken ct)
    {
        if (PluginCapabilities.Of<ICameraMediaSource>(plugin) is not { } source) return false;
        try
        {
            await BoundedAsync(token => source.GetMediaOriginAsync(route.ExternalId, token).AsTask(), new Slot(route.PluginInstanceId, route.ExternalId, Step.Resolve), StepBudget, abandoned, ct);
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PooledPluginCallException ex) { return PoolForwardCodes.RanNothing(ex.Code) || ex.Code == PooledCameraReads.OriginLocalCode; }
        catch (Exception) { return false; }
    }

    private async Task<BabyMonitorVerdict?> ProbeInScopeAsync(IServiceProvider services, IReevePlugin plugin, BabyMonitorCameraRoute route, bool withinWarmup, Call abandoned, CancellationToken ct)
    {
        CameraMediaOrigin? origin;
        try
        {
            var origins = services.GetRequiredService<ICameraMediaOriginResolver>();
            origin = await BoundedAsync(token => origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, token), new Slot(route.PluginInstanceId, route.ExternalId, Step.Resolve), StepBudget, abandoned, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LogOriginNotResolved(logger, ex, route.ExternalId);
            return BabyMonitorVerdict.Failing;
        }
        if (origin is null && await NotReachedAsync(plugin, route, abandoned, ct)) return Absent(withinWarmup);
        Uri? snapshot = null;
        try { if (origin is { SupportsSnapshot: true }) snapshot = origin.ResolveSnapshotUri(); }
        catch (Exception ex)
        {
            LogSnapshotAddressNotBuilt(logger, ex, route.ExternalId);
            return BabyMonitorVerdict.Failing;
        }
        if (origin is not null && snapshot is not null) return await SnapshotAsync(services.GetRequiredService<CameraProxyClient>(), route, origin, snapshot, abandoned, ct);
        return await NegotiationVerdictAsync(services, plugin, route, abandoned, ct);
    }

    private async Task<BabyMonitorVerdict?> NegotiationVerdictAsync(IServiceProvider services, IReevePlugin plugin, BabyMonitorCameraRoute route, Call abandoned, CancellationToken ct)
    {
        try
        {
            var opener = services.GetRequiredService<ICameraWebRtcSessionOpener>();
            return await BoundedAsync(token => opener.CanNegotiateAsync(route.PluginInstanceId, route.ExternalId, token), new Slot(route.PluginInstanceId, route.ExternalId, Step.Negotiate), StepBudget, abandoned, ct)
                ? BabyMonitorVerdict.Ok : PluginCapabilities.Has<ICameraWebRtcSource>(plugin) ? null : BabyMonitorVerdict.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LogNegotiationUnknown(logger, ex, route.ExternalId);
            return null;
        }
    }

    private async Task DisposeQuietlyAsync(AsyncServiceScope scope)
    {
        try { await scope.DisposeAsync(); }
        catch (Exception ex) { logger.LogDebug(ex, "Picture probe scope disposal failed after an abandoned call."); }
    }

    private async Task<BabyMonitorVerdict> SnapshotAsync(CameraProxyClient proxy, BabyMonitorCameraRoute route, CameraMediaOrigin origin, Uri uri, Call abandoned, CancellationToken ct)
    {
        var attempt = media.Value.SnapshotTimeout;
        var settings = plane.Value;
        var onPlane = settings.IsRemuxConfigured && origin.BaseUri == settings.RemuxAddress;
        var budget = onPlane ? TimeSpan.FromTicks(Math.Max(attempt.Ticks, (settings.PlaneReadTimeout + CameraMediaPlaneOptions.LadderStep).Ticks)) : attempt;
        try
        {
            var gotBytes = await BoundedAsync(token => OpenUntilGotBytesAsync(proxy, uri, origin, attempt, onPlane, token), new Slot(route.PluginInstanceId, route.ExternalId, Step.Snapshot), budget, abandoned, ct);
            return gotBytes ? BabyMonitorVerdict.Ok : BabyMonitorVerdict.Failing;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var authority = uri.GetLeftPart(UriPartial.Authority);
                LogPictureSnapshotFailed(logger, ex, authority);
            }
            return BabyMonitorVerdict.Failing;
        }
    }

    private async Task<bool> OpenUntilGotBytesAsync(CameraProxyClient proxy, Uri uri, CameraMediaOrigin origin, TimeSpan attempt, bool onPlane, CancellationToken token)
    {
        while (true)
        {
            var started = time.GetTimestamp();
            var got = false;
            try { got = await OpenOnceAsync(proxy, uri, origin, attempt, token); }
            catch (Exception) when (onPlane && !token.IsCancellationRequested) { }
            if (got || !onPlane) return got;
            var rest = attempt - time.GetElapsedTime(started);
            if (rest > TimeSpan.Zero) await Task.Delay(rest, time, token);
        }
    }

    private static async Task<bool> OpenOnceAsync(CameraProxyClient proxy, Uri uri, CameraMediaOrigin origin, TimeSpan attempt, CancellationToken token)
    {
        using var response = await proxy.OpenAsync(uri, origin.Headers, token, attempt);
        if ((int)response.StatusCode is < 200 or > 299) return false;
        var buffer = new byte[64 * 1024]; var total = 0; int read;
        while (total < MaxSnapshotBytes && (read = await response.Body.ReadAsync(buffer, token)) > 0) total += read;
        return total > 0;
    }

    private async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, Slot slot, TimeSpan budget, Call abandoned, CancellationToken ct)
    {
        lock (gate) { if (!outstanding.Add(slot)) { ct.ThrowIfCancellationRequested(); throw new TimeoutException($"The previous {slot.Step} call is still running."); } }
        var hung = false;
        using var deadline = new CancellationTokenSource(budget, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        var task = Task.Run(() => work(token), CancellationToken.None);
        try { return await task.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!task.IsCompleted)
        {
            hung = true;
            abandoned.Abandoned = task; abandoned.AbandonedSlot = slot;
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!ct.IsCancellationRequested && deadline.IsCancellationRequested) throw new TimeoutException($"No answer within {budget.TotalSeconds:0} s.");
            throw;
        }
        finally { if (!hung) Release(slot); }
    }

    private void Release(Slot slot) { lock (gate) outstanding.Remove(slot); }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Picture probe snapshot of {Authority} failed.")]
    private static partial void LogPictureSnapshotFailed(ILogger logger, Exception exception, string authority);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Picture probe could not resolve the media origin of {SourceId}.")]
    private static partial void LogOriginNotResolved(ILogger logger, Exception exception, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Picture probe could not build the snapshot address of {SourceId}.")]
    private static partial void LogSnapshotAddressNotBuilt(ILogger logger, Exception exception, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Picture probe could not tell whether {SourceId} negotiates.")]
    private static partial void LogNegotiationUnknown(ILogger logger, Exception exception, string sourceId);
}
