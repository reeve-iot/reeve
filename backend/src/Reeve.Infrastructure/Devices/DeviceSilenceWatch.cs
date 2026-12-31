using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices;

internal sealed partial class DeviceSilenceWatch(
    IConfigView<DeviceState> devices,
    DeviceIngestViewCache views,
    ILiveDeviceStates liveStates,
    ISystemClock clock,
    IOptions<AutomationFreshnessOptions> freshness,
    IServiceScopeFactory scopes,
    ILogger<DeviceSilenceWatch> logger)
{
    private const int CheckedAtOnce = 8;

    private readonly Dictionary<Guid, Watched> watched = [];
    private DeviceState? followed;

    public void Reset()
    {
        watched.Clear();
        followed = null;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (devices.TryGet() is not { } state)
        {
            return;
        }

        if (followed is null)
        {
            await StartAsync(state, cancellationToken);
        }
        else if (!ReferenceEquals(followed, state))
        {
            Follow(state);
        }

        followed = state;
        await CheckDueAsync(cancellationToken);
    }

    private async Task StartAsync(DeviceState state, CancellationToken cancellationToken)
    {
        var records = state.Devices.Values.Where(record => record.RetiredAtUtc is null && CanBeSilent(record)).ToArray();
        if (records.Length == 0)
        {
            return;
        }

        var loaded = await views.GetAsync([.. records.Select(record => record.Id)], cancellationToken);
        var reported = await ReportTimesAsync(
            [.. records.SelectMany(record => record.Sources).Select(source => source.Id)], cancellationToken);
        var now = clock.UtcNow;
        foreach (var record in records)
        {
            var active = loaded.GetValueOrDefault(record.Id)?.ActiveSourceId;
            var silent = active is { } sourceId && reported.TryGetValue(sourceId, out var heard)
                && IsSilent(record.DeviceType, record.FreshnessTtlSecondsOverride, heard, now);
            var times = record.Sources.Where(source => reported.ContainsKey(source.Id)).Select(source => reported[source.Id]);
            watched.Add(record.Id, new Watched(record) { CheckAt = silent ? now : NextCrossing(times, now) });
        }
    }

    private async Task<Dictionary<Guid, DateTimeOffset>> ReportTimesAsync(Guid[] sourceIds, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceCurrentStates
            .AsNoTracking()
            .Where(current => sourceIds.Contains(current.DeviceSourceId))
            .Select(current => new { current.DeviceSourceId, current.CapturedAtUtc })
            .ToDictionaryAsync(current => current.DeviceSourceId, current => current.CapturedAtUtc, cancellationToken);
    }

    private void Follow(DeviceState state)
    {
        foreach (var id in watched.Keys.ToArray())
        {
            if (!state.Devices.TryGetValue(id, out var record) || record.RetiredAtUtc is not null)
            {
                watched.Remove(id);
            }
        }

        foreach (var record in state.Devices.Values)
        {
            if (record.RetiredAtUtc is not null)
            {
                continue;
            }

            if (!watched.TryGetValue(record.Id, out var known))
            {
                if (CanBeSilent(record))
                {
                    watched.Add(record.Id, new Watched(record));
                }
            }
            else if (!known.IsShapedAs(record))
            {
                known.Record = record;
                known.Announce = true;
                known.CheckAt = DateTimeOffset.MinValue;
            }
        }
    }

    private async Task CheckDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var due = watched.Values.Where(device => device.CheckAt <= now).ToArray();
        var failures = new ConcurrentQueue<Exception>();
        await Parallel.ForEachAsync(
            due,
            new ParallelOptions { MaxDegreeOfParallelism = CheckedAtOnce, CancellationToken = cancellationToken },
            async (device, stop) =>
            {
                try
                {
                    await CheckAsync(device, stop);
                }
                catch (Exception exception) when (!stop.IsCancellationRequested)
                {
                    failures.Enqueue(exception);
                }
            });
        foreach (var device in due.Where(device => device.Gone))
        {
            watched.Remove(device.Record.Id);
        }

        if (failures.TryPeek(out var first))
        {
            LogNotChecked(logger, first, failures.Count);
        }
    }

    private async Task CheckAsync(Watched device, CancellationToken cancellationToken)
    {
        if (await views.GetAsync(device.Record.Id, cancellationToken) is not { } view)
        {
            device.Gone = true;
            return;
        }

        var readings = await liveStates.ReadAsync(
            [new AskedDevice(view.Id, [.. view.Sources.Select(source => source.Id)])], cancellationToken);
        var held = readings[view.Id].Sources;
        var now = clock.UtcNow;
        var spoken = Array.Find(held, state => state.SourceId == view.ActiveSourceId);
        var silent = spoken is not null
            && IsSilent(view.DeviceType, view.FreshnessTtlSecondsOverride, spoken.CapturedAtUtc, now);
        if (spoken is not null && (silent != device.Told || device.Announce))
        {
            await SendAsync(view, spoken, now, cancellationToken);
        }

        device.Told = silent;
        device.Announce = false;
        device.CheckAt = silent ? now : NextCrossing(held.Select(state => state.CapturedAtUtc), now);
        device.Gone = !CanBeSilent(device.Record);
    }

    private async Task SendAsync(
        DeviceIngestView view, HeldSourceState held, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var lost = await scope.ServiceProvider.GetRequiredService<SessionLossReader>()
            .ReadLostAsync([view.ActiveSource!.PluginInstanceId], cancellationToken);
        var spoken = new SpokenState(
            held.SourceId, RawOf(held), ValuesOf(view, held), held.CapturedAtUtc, held.CapturedAtUtc, held.CapturedAtUtc);
        await DeviceStateMessage.Of(view, spoken, now, freshness.Value, lost.Count > 0)
            .SendAsync(scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>(), cancellationToken);
    }

    private static JsonElement? RawOf(HeldSourceState held)
    {
        if (string.IsNullOrEmpty(held.RawPayloadJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(held.RawPayloadJson);
        return document.RootElement.Clone();
    }

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? ValuesOf(
        DeviceIngestView view, HeldSourceState held)
    {
        if (held.TypedStateJson is not { } typed)
        {
            return null;
        }

        using var document = JsonDocument.Parse(typed);
        return DeviceProjection.BuildCanonicalState(
            CanonicalDeviceStateReader.ReadTypedState(document), view.OutboundDescriptorOf(held.SourceId));
    }

    private bool IsSilent(string deviceType, int? window, DateTimeOffset heard, DateTimeOffset now) =>
        DeviceFreshnessLabel.IsSilent(deviceType, window, heard, now, freshness.Value);

    private DateTimeOffset NextCrossing(IEnumerable<DateTimeOffset> reports, DateTimeOffset now)
    {
        var silentAfter = freshness.Value.SilentAfter;
        return reports.Select(report => report + silentAfter).Where(crossing => crossing >= now)
            .DefaultIfEmpty(now + silentAfter).Min();
    }

    private static bool CanBeSilent(DeviceRecord record) =>
        DeviceFreshnessLabel.CanBeSilent(record.DeviceType, record.FreshnessTtlSecondsOverride);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} device(s) could not be checked for silence and are tried again in a minute.")]
    private static partial void LogNotChecked(ILogger logger, Exception exception, int count);

    private sealed class Watched(DeviceRecord record)
    {
        public DeviceRecord Record { get; set; } = record;

        public DateTimeOffset CheckAt { get; set; } = DateTimeOffset.MinValue;

        public bool Told { get; set; }

        public bool Announce { get; set; }

        public bool Gone { get; set; }

        public bool IsShapedAs(DeviceRecord other) =>
            Record.DeviceType == other.DeviceType
            && Record.FreshnessTtlSecondsOverride == other.FreshnessTtlSecondsOverride
            && Record.Sources.AsSpan().SequenceEqual(other.Sources.AsSpan());
    }
}
