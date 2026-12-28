using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class CameraMotionRepeaters : IAsyncDisposable
{
    private readonly Guid _instanceId;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeviceIngestViewCache _views;
    private readonly Func<Guid, Guid, CancellationToken, Task<bool>> _stillMoves;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Repeater> _bySource = new(StringComparer.Ordinal);
    private bool _disposed;

    public CameraMotionRepeaters(
        Guid instanceId,
        IServiceScopeFactory scopeFactory,
        DeviceIngestViewCache views,
        Func<Guid, Guid, CancellationToken, Task<bool>> stillMoves,
        TimeProvider time,
        ILogger logger)
    {
        _instanceId = instanceId;
        _scopeFactory = scopeFactory;
        _views = views;
        _stillMoves = stillMoves;
        _time = time;
        _logger = logger;
    }

    internal int RunningCount
    {
        get { lock (_gate) return _bySource.Count; }
    }

    public async Task StartOrKeepAsync(
        string sourceId,
        Guid logicalDeviceId,
        Guid deviceSourceId,
        string? deviceType,
        DateTimeOffset? observedAt,
        CancellationToken cancellationToken)
    {
        var placement = new Placement(logicalDeviceId, deviceSourceId);
        lock (_gate)
        {
            if (_disposed) return;
            if (!_bySource.TryGetValue(sourceId, out var running) || running.Ending)
            {
                var repeater = new Repeater(sourceId, placement);
                _bySource[sourceId] = repeater;
                var timer = new PeriodicTimer(CameraMotionReporting.RepeatEvery, _time);
                repeater.Loop = UnflowedStart.Run(() => RunAsync(repeater, timer));
            }
            else
            {
                running.Placement = placement;
            }
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICameraMotionGate>()
                .OnHeartbeatAsync(logicalDeviceId, deviceType, observedAt, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Plugin instance {InstanceId}: the motion heartbeat for {SourceId} could not be sent; the next repeat follows.", _instanceId, sourceId);
        }
    }

    public async Task StopAsync(string sourceId)
    {
        Repeater? repeater;
        lock (_gate)
        {
            if (!_bySource.Remove(sourceId, out repeater)) return;
        }

        repeater.Cancel();
        await repeater.Loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<Repeater> all;
        lock (_gate)
        {
            _disposed = true;
            all = [.. _bySource.Values];
            _bySource.Clear();
        }

        foreach (var repeater in all) repeater.Cancel();
        foreach (var repeater in all) await repeater.Loop.ConfigureAwait(false);
    }

    private async Task RunAsync(Repeater repeater, PeriodicTimer timer)
    {
        try
        {
            using var owned = timer;
            while (await timer.WaitForNextTickAsync(repeater.Token).ConfigureAwait(false))
            {
                if (!await TickAsync(repeater).ConfigureAwait(false)) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
            {
                if (_bySource.TryGetValue(repeater.SourceId, out var current) && ReferenceEquals(current, repeater))
                    _bySource.Remove(repeater.SourceId);
            }

            repeater.Release();
        }
    }

    private async Task<bool> TickAsync(Repeater repeater)
    {
        var tickTime = _time.GetUtcNow();
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var placement = repeater.Placement;
            var view = await _views.GetAsync(placement.LogicalDeviceId, repeater.Token).ConfigureAwait(false);
            if (view is null || !Holds(view, placement.DeviceSourceId))
            {
                var runtime = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
                var resolved = await runtime.FindByExternalIdAsync(_instanceId, repeater.SourceId, repeater.Token).ConfigureAwait(false);
                if (resolved is null) return Ends(repeater);

                placement = new Placement(resolved.LogicalDeviceId, resolved.DeviceSourceId);
                repeater.Placement = placement;
                view = await _views.GetAsync(placement.LogicalDeviceId, repeater.Token).ConfigureAwait(false);
            }

            if (view is null || !MotionGateDecision.IsCameraType(view.DeviceType) || IsOffline(view, placement.DeviceSourceId)) return Ends(repeater);
            if (!await _stillMoves(placement.LogicalDeviceId, placement.DeviceSourceId, repeater.Token).ConfigureAwait(false)) return Ends(repeater);

            repeater.Token.ThrowIfCancellationRequested();
            await scope.ServiceProvider.GetRequiredService<ICameraMotionGate>()
                .OnHeartbeatAsync(placement.LogicalDeviceId, view.DeviceType, tickTime, repeater.Token).ConfigureAwait(false);
            repeater.Failing = false;
        }
        catch (OperationCanceledException) when (repeater.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!repeater.Failing)
            {
                _logger.LogWarning(ex, "Plugin instance {InstanceId}: a motion repeat for {SourceId} failed; the repeater goes on.", _instanceId, repeater.SourceId);
            }

            repeater.Failing = true;
        }

        return true;
    }

    private static bool Holds(DeviceIngestView view, Guid deviceSourceId) => view.Sources.Any(source => source.Id == deviceSourceId);

    private static bool IsOffline(DeviceIngestView view, Guid deviceSourceId) =>
        view.Sources.Any(source => source.Id == deviceSourceId && source.Health == SourceHealth.Offline);

    private static bool Ends(Repeater repeater)
    {
        repeater.Ending = true;
        return false;
    }

    private readonly record struct Placement(Guid LogicalDeviceId, Guid DeviceSourceId);

    private sealed class Repeater
    {
        private readonly CancellationTokenSource _cts = new();

        private readonly Lock _placementGate = new();
        private Placement _placement;

        public Repeater(string sourceId, Placement placement)
        {
            SourceId = sourceId;
            _placement = placement;
            Token = _cts.Token;
        }

        public string SourceId { get; }

        public Placement Placement
        {
            get { lock (_placementGate) return _placement; }
            set { lock (_placementGate) _placement = value; }
        }

        public CancellationToken Token { get; }

        public Task Loop { get; set; } = Task.CompletedTask;

        public bool Failing { get; set; }

        public volatile bool Ending;

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Release() => _cts.Dispose();
    }
}
