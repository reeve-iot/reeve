using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security;

public sealed partial class BlockedEgressWriter : BackgroundService
{
    private readonly BlockedEgressRecorder _recorder;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EgressLogOptions _options;
    private readonly ISystemClock _clock;
    private readonly ILogger<BlockedEgressWriter> _logger;
    private readonly OpenEgressAlerts _openAlerts;
    private const string NoHost = "(none)";
    private const int MaxHostLength = 255;
    private const int MaxSchemeLength = 16;
    private const int MaxResolvedIpLength = 64;
    private const int MaxReasonLength = 64;
    private const int MaxSubsystemLength = 64;
    private const int MaxPluginTypeIdLength = 256;

    private readonly Dictionary<HourlyRowKey, Guid> _rowsOfThisHour = [];
    private DateTimeOffset _hour;
    private long _sheddedCount;
    private long _lastLoggedDropped;
    private long _lastLoggedShedded;

    public BlockedEgressWriter(
        BlockedEgressRecorder recorder,
        IServiceScopeFactory scopeFactory,
        IOptions<EgressLogOptions> options,
        ISystemClock clock,
        ILogger<BlockedEgressWriter> logger,
        OpenEgressAlerts openAlerts)
    {
        _openAlerts = openAlerts;
        _recorder = recorder;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
    }

    internal long SheddedCount => Interlocked.Read(ref _sheddedCount);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogWriterStarting(_logger, _options.FlushWindow, _options.FlushBatchSize);

        try
        {
            while (await _recorder.Reader.WaitToReadAsync(stoppingToken))
            {
                try
                {
                    await Task.Delay(_options.FlushWindow, stoppingToken);
                    await FlushOnceAsync(stoppingToken);
                    LogLoadSheddingDeltas();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Blocked-egress flush failed; continuing.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        if (ExecuteTask is not null)
        {
            await ExecuteTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        try
        {
            while (await FlushOnceAsync(cancellationToken) > 0)
            {
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Blocked-egress writer failed to drain on shutdown.");
        }
    }

    internal async Task<int> FlushOnceAsync(CancellationToken cancellationToken)
    {
        var coalesced = new Dictionary<CoalesceKey, Pending>();
        var drained = Drain(coalesced);

        if (coalesced.Count == 0)
        {
            return drained;
        }

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        ForgetRowsOfEarlierHours();
        var added = new List<(HourlyRowKey Key, Guid RowId)>();
        foreach (var (key, pending) in coalesced.ToArray())
        {
            var s = pending.Signal;
            var rowKey = new HourlyRowKey(key, s.WorkflowExecutionId, s.ActorUserId);
            if (await CountInRowOfThisHourAsync(dbContext, rowKey, pending, cancellationToken))
            {
                continue;
            }

            var rowId = Guid.NewGuid();
            try
            {
                dbContext.BlockedEgressEvents.Add(new BlockedEgressEvent(
                    rowId, pending.Host, s.Port, Fit(s.Scheme, MaxSchemeLength), Fit(s.ResolvedIp, MaxResolvedIpLength),
                    Fit(s.Reason, MaxReasonLength)!, Fit(s.Subsystem, MaxSubsystemLength)!,
                    Fit(s.PluginTypeId, MaxPluginTypeIdLength), s.PluginInstanceId, s.WorkflowExecutionId, s.ActorUserId,
                    pending.FirstSeenUtc, pending.LastSeenUtc, pending.OccurrenceCount));
                added.Add((rowKey, rowId));
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning(ex, "A blocked-egress signal from {Subsystem} could not be recorded.", s.Subsystem);
                coalesced.Remove(key);
            }
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        foreach (var (key, rowId) in added)
        {
            _rowsOfThisHour[key] = rowId;
        }

        var alerts = scope.ServiceProvider.GetRequiredKeyedService<IAlertRegistry>(CoalescingAlertRegistry.StoreKey);
        foreach (var pending in coalesced.Values)
        {
            try
            {
                await RaiseAsync(alerts, pending, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The egress denial of {Host} was recorded but its alert could not be raised.", pending.Host);
            }
        }
        return drained;
    }

    private void ForgetRowsOfEarlierHours()
    {
        var now = _clock.UtcNow;
        var hour = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour));
        if (hour != _hour)
        {
            _rowsOfThisHour.Clear();
            _hour = hour;
        }
    }

    private async Task<bool> CountInRowOfThisHourAsync(
        ReeveDbContext dbContext, HourlyRowKey key, Pending pending, CancellationToken cancellationToken) =>
        _rowsOfThisHour.TryGetValue(key, out var rowId)
        && await dbContext.BlockedEgressEvents
            .Where(row => row.Id == rowId)
            .ExecuteUpdateAsync(
                row => row
                    .SetProperty(entity => entity.OccurrenceCount, entity => entity.OccurrenceCount + pending.OccurrenceCount)
                    .SetProperty(entity => entity.LastSeenUtc, pending.LastSeenUtc),
                cancellationToken) > 0;

    private int Drain(Dictionary<CoalesceKey, Pending> coalesced)
    {
        var perHost = new Dictionary<string, int>(StringComparer.Ordinal);

        var drained = 0;
        while (drained < _options.FlushBatchSize && _recorder.Reader.TryRead(out var signal))
        {
            drained++;
            var now = _clock.UtcNow;
            var host = string.IsNullOrWhiteSpace(signal.Host) ? NoHost : signal.Host.ToLowerInvariant();
            if (host.Length > MaxHostLength) host = host[..MaxHostLength];
            var key = new CoalesceKey(EgressAlertSubject.Of(signal), signal.PluginInstanceId, host, signal.Port, signal.Reason);

            if (coalesced.TryGetValue(key, out var pending))
            {
                pending.OccurrenceCount++;
                pending.LastSeenUtc = now;
                continue;
            }

            var hostCount = perHost.TryGetValue(host, out var c) ? c : 0;
            if (hostCount >= _options.PerHostPerWindowCap)
            {
                Interlocked.Increment(ref _sheddedCount);
                continue;
            }
            perHost[host] = hostCount + 1;
            coalesced[key] = new Pending(signal, host, now);
        }

        return drained;
    }

    private static string? Fit(string? value, int maxLength)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: var length } && length > maxLength ? trimmed[..maxLength] : value;
    }

    private async Task RaiseAsync(IAlertRegistry alerts, Pending pending, CancellationToken cancellationToken)
    {
        var signal = pending.Signal;
        if (EgressAlertFingerprint.TryCreate(signal) is not { } fingerprint)
        {
            LogDenialWithoutHost(_logger, signal.Reason);
            return;
        }

        var kind = AlertKindCatalog.All["egress.denied"];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["subject"] = signal.PluginTypeId ?? signal.Subsystem,
            ["host"] = fingerprint.Parameters["host"],
            ["port"] = fingerprint.Parameters["port"],
            ["reason"] = EgressDenialReason.Describe(signal.Reason),
        });
        var request = new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload(message, null, null, null, null), pending.LastSeenUtc);
        AlertRaiseValidator.Validate(request, pending.OccurrenceCount);
        await alerts.RaiseAsync(request, pending.OccurrenceCount, cancellationToken).ConfigureAwait(false);
        _openAlerts.MarkOpen(fingerprint);
    }

    private void LogLoadSheddingDeltas()
    {
        var dropped = _recorder.DroppedCount;
        var shedded = SheddedCount;
        var droppedDelta = dropped - _lastLoggedDropped;
        var sheddedDelta = shedded - _lastLoggedShedded;

        if (droppedDelta <= 0 && sheddedDelta <= 0)
        {
            return;
        }

        LogLoadShedding(_logger, droppedDelta, dropped, sheddedDelta, shedded);
        _lastLoggedDropped = dropped;
        _lastLoggedShedded = shedded;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A denial with no host ({Reason}) has no alert to raise.")]
    private static partial void LogDenialWithoutHost(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Blocked-egress load-shedding: {DroppedDelta} channel-dropped (total {Dropped}), {SheddedDelta} per-host-capped (total {Shedded}).")]
    private static partial void LogLoadShedding(ILogger logger, long droppedDelta, long dropped, long sheddedDelta, long shedded);

    [LoggerMessage(Level = LogLevel.Information, Message = "Blocked-egress writer starting (flush window {Window}, batch {Batch}).")]
    private static partial void LogWriterStarting(ILogger logger, TimeSpan window, int batch);

    private sealed class Pending
    {
        public Pending(BlockedEgressSignal signal, string host, DateTimeOffset now)
        {
            Signal = signal;
            Host = host;
            FirstSeenUtc = now;
            LastSeenUtc = now;
            OccurrenceCount = 1;
        }

        public BlockedEgressSignal Signal { get; }
        public string Host { get; }
        public DateTimeOffset FirstSeenUtc { get; }
        public DateTimeOffset LastSeenUtc { get; set; }
        public int OccurrenceCount { get; set; }
    }

    private readonly record struct CoalesceKey(
        string Subsystem, Guid? PluginInstanceId, string Host, int? Port, string Reason);

    private readonly record struct HourlyRowKey(CoalesceKey Denial, Guid? WorkflowExecutionId, Guid? ActorUserId);
}
