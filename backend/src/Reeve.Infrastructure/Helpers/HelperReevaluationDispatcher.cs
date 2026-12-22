using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Helpers;

public sealed partial class HelperReevaluationDispatcher : IHostedService
{
    private readonly IDeviceStateFeed _stateFeed;
    private readonly HelperGraphs _graphs;
    private readonly IHelperEvaluationQueue _queue;
    private readonly HelperMetrics _metrics;
    private readonly ISystemClock _clock;
    private readonly IReplicaPhase _phase;
    private readonly ILogger<HelperReevaluationDispatcher> _logger;

    private readonly TimeSpan _staleTtl;
    private readonly TimeSpan _sourceTimeWindow;

    private readonly Func<DeviceStateSnapshot, CancellationToken, Task> _handler;

    public HelperReevaluationDispatcher(
        IDeviceStateFeed stateFeed,
        HelperGraphs graphs,
        IHelperEvaluationQueue queue,
        HelperMetrics metrics,
        ISystemClock clock,
        IReplicaPhase phase,
        IOptions<AutomationFreshnessOptions> freshnessOptions,
        IOptions<TelemetryIngestOptions> telemetryIngestOptions,
        ILogger<HelperReevaluationDispatcher> logger)
    {
        _stateFeed = stateFeed;
        _graphs = graphs;
        _queue = queue;
        _metrics = metrics;
        _clock = clock;
        _phase = phase;
        _staleTtl = freshnessOptions.Value.StaleTtl;
        _sourceTimeWindow = telemetryIngestOptions.Value.SourceTimeWindow;
        _logger = logger;
        _handler = OnStateSnapshotAsync;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stateFeed.Subscribe(_handler);
        _logger.LogInformation("HelperReevaluationDispatcher subscribed to device-state feed.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stateFeed.Unsubscribe(_handler);
        _logger.LogInformation("HelperReevaluationDispatcher unsubscribed from device-state feed.");
        return Task.CompletedTask;
    }

    private Task OnStateSnapshotAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (StateFreshnessGate.IsStale(snapshot, _clock, _staleTtl, _sourceTimeWindow, out var staleAge))
        {
            LogHelperStaleStateDropped(_logger, snapshot.LogicalDeviceId, staleAge.TotalSeconds, _staleTtl.TotalSeconds);
            return Task.CompletedTask;
        }

        if (_phase.Current != ReplicaPhase.Serving || _graphs.TryGet() is not { } graph)
            return Task.CompletedTask;

        if (snapshot.SourceId.StartsWith(HelperEventConstants.SourceIdPrefix, StringComparison.Ordinal))
            DispatchForHelper(snapshot, graph);
        else
            DispatchForDevice(snapshot, graph);
        return Task.CompletedTask;
    }

    private void DispatchForDevice(DeviceStateSnapshot snapshot, HelperGraph graph)
    {
        var affectedHelpers = graph.DependentsOfDevice(snapshot.LogicalDeviceId);
        if (affectedHelpers.Count == 0)
        {
            return;
        }
        Enqueue(affectedHelpers, HelperTriggerSource.Device, graph.DeviceNameOf(snapshot.LogicalDeviceId) ?? snapshot.LogicalDeviceId.ToString());
    }

    private void DispatchForHelper(DeviceStateSnapshot snapshot, HelperGraph graph)
    {
        var envelope = HelperEventState.TryParse(snapshot.StateJson, out var parsedEnvelope) ? parsedEnvelope : null;
        var helperName = NormalizeNonEmpty(envelope?.HelperName);
        if (helperName == null)
        {
            LogSnapshotLackedHelperName(_logger, snapshot.SourceId);
            return;
        }

        var standaloneKey = $"helper:{helperName}";
        var attachedDeviceName = envelope?.AttachedToLogicalDeviceId is { } attachedId
            ? graph.DeviceNameOf(attachedId)
            : null;
        var attachedKey = attachedDeviceName != null
            ? $"helper:{attachedDeviceName}:{helperName}"
            : null;

        IReadOnlySet<Guid> affectedHelpers = graph.DependentsOfKey(standaloneKey);
        if (attachedKey != null)
            affectedHelpers = UnionSets(affectedHelpers, graph.DependentsOfKey(attachedKey));
        if (affectedHelpers.Count == 0)
            return;

        Enqueue(
            affectedHelpers,
            HelperTriggerSource.Helper,
            attachedKey != null ? $"{standaloneKey} | {attachedKey}" : standaloneKey);
    }

    private void Enqueue(IReadOnlySet<Guid> affectedHelpers, string triggerSource, string lookupDescription)
    {
        var now = _clock.UtcNow;
        foreach (var helperId in affectedHelpers)
        {
            _queue.Enqueue(new HelperEvaluationRequest(helperId, triggerSource, now));
            _metrics.RecordEvaluationTriggered(triggerSource);
        }

        LogReevaluationDispatched(_logger, affectedHelpers.Count, lookupDescription, triggerSource);
    }

    private static IReadOnlySet<Guid> UnionSets(IReadOnlySet<Guid> a, IReadOnlySet<Guid> b)
    {
        if (b.Count == 0) return a;
        if (a.Count == 0) return b;
        var union = new HashSet<Guid>(a);
        foreach (var id in b) union.Add(id);
        return union;
    }

    private static string? NormalizeNonEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    [LoggerMessage(Level = LogLevel.Trace, Message = "Helper snapshot with SourceId={SourceId} lacked a helperName field; skipping.")]
    private static partial void LogSnapshotLackedHelperName(ILogger logger, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dispatched {Count} helper re-evaluation request(s) for '{Lookup}' (trigger: {Source}).")]
    private static partial void LogReevaluationDispatched(ILogger logger, int count, string lookup, string source);

    [LoggerMessage(Level = LogLevel.Debug, Message = "HelperReevaluation: dropping stale state for device {LogicalDeviceId} before recompute (source age {AgeSeconds:F1}s > TTL {TtlSeconds:F0}s).")]
    private static partial void LogHelperStaleStateDropped(ILogger logger, Guid logicalDeviceId, double ageSeconds, double ttlSeconds);
}

public static class HelperTriggerSource
{
    public const string Device = "device";
    public const string Helper = "helper";
    public const string User = "user";

    public const string Time = "time";
}
