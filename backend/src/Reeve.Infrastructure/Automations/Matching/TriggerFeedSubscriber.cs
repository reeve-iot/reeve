using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed partial class TriggerFeedSubscriber(
    IDeviceStateWriteFeed stateFeed,
    IDeviceEventFeed eventFeed,
    AutomationTriggerIndexes indexes,
    IAutomationFires fires,
    ISystemClock clock,
    IOptions<AutomationFreshnessOptions> freshness,
    IOptions<TelemetryIngestOptions> telemetryIngest,
    ILogger<TriggerFeedSubscriber> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        stateFeed.Subscribe(OnStateAsync);
        eventFeed.Subscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        stateFeed.Unsubscribe(OnStateAsync);
        eventFeed.Unsubscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    private Task OnStateAsync(DeviceStateSnapshot report, DeviceStateWrite? write, CancellationToken cancellationToken)
    {
        if (indexes.TryGetCurrent() is { } index)
        {
            if (report.SourceId.StartsWith(HelperEventConstants.SourceIdPrefix, StringComparison.Ordinal))
            {
                MatchHelper(index, report);
            }
            else
            {
                MatchDevice(index, report, write);
            }
        }

        return Task.CompletedTask;
    }

    private Task OnEventAsync(DeviceEventSnapshot report, CancellationToken cancellationToken)
    {
        if (indexes.TryGetCurrent() is { } index)
        {
            foreach (var (row, matcher) in index.OnDeviceEvent(report.LogicalDeviceId))
            {
                Enqueue(row, matcher.Match(report), report.OccurredAtUtc, report.LogicalDeviceId);
            }
        }

        return Task.CompletedTask;
    }

    private void MatchHelper(AutomationTriggerIndex index, DeviceStateSnapshot report)
    {
        var triggers = index.OnHelperState(report.LogicalDeviceId);
        if (!triggers.Any() || IsStale(report, "helper") || !HelperEventState.TryParse(report.StateJson, out var change) || change is null)
        {
            return;
        }

        foreach (var (row, matcher) in triggers)
        {
            Enqueue(row, matcher.Match(change), report.CapturedAtUtc, firingDeviceId: null);
        }
    }

    private void MatchDevice(AutomationTriggerIndex index, DeviceStateSnapshot report, DeviceStateWrite? write)
    {
        var triggers = index.OnDeviceState(report.LogicalDeviceId);
        if (!triggers.Any() || IsStale(report, "device"))
        {
            return;
        }

        foreach (var (row, matcher) in triggers)
        {
            Enqueue(row, matcher.Match(report, write), report.CapturedAtUtc, report.LogicalDeviceId);
        }
    }

    private bool IsStale(DeviceStateSnapshot report, string subject)
    {
        var staleTtl = freshness.Value.StaleTtl;
        if (!StateFreshnessGate.IsStale(report, clock, staleTtl, telemetryIngest.Value.SourceTimeWindow, out var age))
        {
            return false;
        }

        LogStaleReport(logger, subject, report.LogicalDeviceId, age.TotalSeconds, staleTtl.TotalSeconds);
        return true;
    }

    private void Enqueue(EnabledTrigger row, TriggerMatch? match, DateTimeOffset occurredAtUtc, Guid? firingDeviceId)
    {
        if (match is not null)
        {
            fires.Enqueue(new AutomationFire(
                row.AutomationId, row.Id, row.TriggerTypeId, row.ConfigurationJson,
                occurredAtUtc, match.Payload, firingDeviceId, match.Interval));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A state of {Subject} {Id} starts no automation: it comes from a report observed {AgeSeconds:F1}s ago, and the limit is {TtlSeconds:F0}s.")]
    private static partial void LogStaleReport(ILogger logger, string subject, Guid id, double ageSeconds, double ttlSeconds);
}
