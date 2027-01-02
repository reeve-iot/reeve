using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices;

public interface IActiveSourceSwitches
{
    Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlySet<Guid>? alreadyFed = null);
}

public sealed partial class ActiveSourceSwitches(
    DeviceIngestViewCache views,
    ILiveDeviceStates liveStates,
    InfrastructureTypedDeviceStateFeed typedFeed,
    HelperGraphs graphs,
    IHelperEvaluationRequests helpers,
    HelperMetrics metrics,
    ISystemClock clock,
    IOptions<AutomationFreshnessOptions> freshness,
    IOptions<TelemetryIngestOptions> telemetryIngest,
    ILogger<ActiveSourceSwitches> logger) : IActiveSourceSwitches
{
    public async Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlySet<Guid>? alreadyFed = null)
    {
        Guid[] concerned = [.. logicalDeviceIds.Where(id => alreadyFed?.Contains(id) != true || DependentsOf(id).Count > 0)];
        if (concerned.Length == 0)
        {
            return;
        }

        try
        {
            var found = await views.GetAsync(concerned, CancellationToken.None);
            await Task.WhenAll(found.Values
                .Where(view => view.ActiveSourceId is not null)
                .Select(view => TellAsync(view, alreadyFed?.Contains(view.Id) != true)));
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    private async Task TellAsync(DeviceIngestView view, bool feed)
    {
        DeviceReading? reading = null;
        await AttemptAsync(view.Id, async () => reading = await ReadAsync(view));
        var held = reading?.Sources.FirstOrDefault(source => source.SourceId == view.ActiveSourceId);
        if (feed && reading is not null && held is not null)
        {
            await AttemptAsync(view.Id, () => FeedAsync(view, held, reading.WaitingRuns));
        }

        await RequestHelpersAsync(view.Id, held?.ValueAtUtc);
    }

    private async Task<DeviceReading> ReadAsync(DeviceIngestView view) =>
        (await liveStates.ReadAsync(
            [new AskedDevice(view.Id, [.. view.Sources.Select(source => source.Id)])], CancellationToken.None))[view.Id];

    private Task FeedAsync(DeviceIngestView view, HeldSourceState held, WaitingRun[] waitingRuns)
    {
        using var typedState = held.TypedStateJson is null ? null : JsonDocument.Parse(held.TypedStateJson);
        if (CanonicalDeviceStateReader.ReadTypedState(typedState, view.ActiveDescriptor) is not { } state)
        {
            return Task.CompletedTask;
        }

        var snapshot = TypedDeviceSnapshots.Build(
            view.Id, view.ActiveExternalId, view.DeviceType, view.Availability, state, clock.UtcNow, view.ActiveDescriptor);
        return typedFeed.PublishAsync(
            snapshot, CanonicalDeviceStateMap.Build(state, view.ActiveDescriptor),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(held.SourceId, held.StateVersion, waitingRuns),
            CancellationToken.None);
    }

    private IReadOnlySet<Guid> DependentsOf(Guid logicalDeviceId) =>
        graphs.TryGet()?.DependentsOfDevice(logicalDeviceId) ?? (IReadOnlySet<Guid>)new HashSet<Guid>();

    private async Task RequestHelpersAsync(Guid logicalDeviceId, DateTimeOffset? valueAtUtc)
    {
        var lateReportAtUtc = StateFreshnessGate.IsStale(
            valueAtUtc, clock.UtcNow, clock, freshness.Value.StaleTtl, telemetryIngest.Value.SourceTimeWindow, out _)
            ? valueAtUtc
            : null;
        await Task.WhenAll(DependentsOf(logicalDeviceId).Select(helperId =>
        {
            metrics.RecordEvaluationTriggered(HelperTriggerSource.Device);
            return helpers.RequestAfterSwitchAsync(helperId, logicalDeviceId, lateReportAtUtc);
        }));
    }

    private async Task AttemptAsync(Guid logicalDeviceId, Func<Task> announce)
    {
        try
        {
            await announce();
        }
        catch (Exception exception)
        {
            LogPartlyAnnounced(logger, exception, logicalDeviceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source changed on {DeviceCount} devices, but nothing was told about it. Helpers and waiting runs see the new source at its next report.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source of logical device {LogicalDeviceId} changed, but not everything was told about it. What was missed sees the new source at its next report.")]
    private static partial void LogPartlyAnnounced(ILogger logger, Exception exception, Guid logicalDeviceId);
}
