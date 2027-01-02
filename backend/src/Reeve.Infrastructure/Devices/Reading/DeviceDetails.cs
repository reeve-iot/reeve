using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Devices.Reading;

public sealed class DeviceDetails(
    IConfigView<DeviceState> devices,
    IConfigView<AccessState> access,
    IConfigView<PluginConfig> pluginConfig,
    DeviceIngestViewCache ingestViews,
    ILiveDeviceStates liveStates,
    SessionLossReader sessionLoss,
    DeviceAccessContextProvider accessContexts,
    ISystemClock systemClock,
    IOptions<AutomationFreshnessOptions>? freshnessOptions = null)
{
    private readonly AutomationFreshnessOptions freshness = freshnessOptions?.Value ?? new AutomationFreshnessOptions();

    internal async Task<TypedDeviceDetailResponse> ReadOneAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken) =>
        (await ReadManyAsync(userId, [deviceId], cancellationToken)).SingleOrDefault()
        ?? throw new DeviceNotFoundException(deviceId);

    internal async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> ReadManyAsync(
        Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        var context = await accessContexts.GetAsync(userId, cancellationToken);
        var visible = await FindVisibleAsync(deviceIds, context, now, cancellationToken);
        var composable = await WithViewsAsync(visible, cancellationToken);
        var readings = await ReadGrainsAsync(composable, cancellationToken);
        var home = new Home(
            context,
            now,
            pluginConfig.Current,
            access.Current,
            await ReadLostInstancesAsync(composable, cancellationToken),
            await ReadReplacementsAsync(composable, context, now, cancellationToken));
        return composable.Select(device => Compose(device, readings[device.View.Id], home)).ToArray();
    }

    private async Task<VisibleDevice[]> FindVisibleAsync(
        IReadOnlyCollection<Guid> deviceIds, UserAccessContext context, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = devices.Current;
        var viewable = new List<VisibleDevice>();
        foreach (var deviceId in deviceIds.Distinct().Order())
        {
            if (state.TryGetRecord(deviceId, out var record)
                && DeviceAccessContextProvider.ResolveAccess(context, deviceId, now) is { CanView: true } effective)
            {
                viewable.Add(new VisibleDevice(record, effective));
            }
        }

        var inScope = await accessContexts.FilterWithinPatScopeAsync(
            [.. viewable.Select(device => device.Record.Id)], cancellationToken);
        return [.. viewable.Where(device => inScope.Contains(device.Record.Id))];
    }

    private async Task<ComposableDevice[]> WithViewsAsync(VisibleDevice[] visible, CancellationToken cancellationToken)
    {
        var views = await ingestViews.GetAsync([.. visible.Select(device => device.Record.Id)], cancellationToken);
        await ingestViews.FillCapabilitiesAsync([.. views.Values], cancellationToken);
        return
        [
            .. visible
                .Where(device => views.ContainsKey(device.Record.Id))
                .Select(device => new ComposableDevice(device.Record, device.Access, views[device.Record.Id])),
        ];
    }

    private Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadGrainsAsync(
        ComposableDevice[] composable, CancellationToken cancellationToken) =>
        liveStates.ReadAsync(
            [.. composable.Select(device => new AskedDevice(device.View.Id, [.. device.View.Sources.Select(source => source.Id)]))],
            cancellationToken);

    private async Task<IReadOnlySet<Guid>> ReadLostInstancesAsync(
        ComposableDevice[] composable, CancellationToken cancellationToken) =>
        (await sessionLoss.ReadLostAsync(
            composable.Select(device => device.View.ActiveSource?.PluginInstanceId).OfType<Guid>(), cancellationToken)).Lost;

    private async Task<IReadOnlyDictionary<Guid, Replacement>> ReadReplacementsAsync(
        ComposableDevice[] composable, UserAccessContext context, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = devices.Current;
        var viewable = composable
            .Select(device => device.Record)
            .Where(record => record.RetiredAtUtc is not null)
            .Select(record => record.ReplacedByDeviceId)
            .OfType<Guid>()
            .Where(id => state.TryGetRecord(id, out _) && DeviceAccessContextProvider.ResolveAccess(context, id, now).CanView)
            .Distinct()
            .ToArray();
        var disclosed = await accessContexts.FilterWithinPatScopeAsync(viewable, cancellationToken);
        return composable.ToDictionary(device => device.Record.Id, device => ReplacementOf(device.Record, state, disclosed));
    }

    private static Replacement ReplacementOf(DeviceRecord record, DeviceState state, IReadOnlySet<Guid> disclosed)
    {
        if (record.RetiredAtUtc is null)
        {
            return new Replacement.None();
        }

        if (record.ReplacedByDeviceId is not { } id || !state.TryGetRecord(id, out var replacement))
        {
            return new Replacement.Removed();
        }

        return disclosed.Contains(id) ? new Replacement.Named(id, replacement.FriendlyName) : new Replacement.Undisclosed();
    }

    private TypedDeviceDetailResponse Compose(ComposableDevice device, DeviceReading reading, Home home)
    {
        var (record, effective, view) = device;
        var capabilities = view.Capabilities!.Value;
        var shown = ShownState.Of(view.ActiveSource, reading);
        var descriptor = view.OutboundDescriptor;
        var canonical = ReadCanonical(shown.TypedStateJson);
        var (pluginTypeId, pluginDisplayName) = view.ActiveSource is { } active
            ? home.Plugins.AttributionOf(active.PluginInstanceId)
            : (null, null);
        var ttl = DeviceFreshnessLabel.ResolveTtl(record.DeviceType, freshness, record.FreshnessTtlSecondsOverride);
        var sessionLost = view.ActiveSource is { } source && home.LostInstances.Contains(source.PluginInstanceId);

        var response = new TypedDeviceDetailResponse(
            record.Id,
            view.ActiveExternalId,
            record.FriendlyName,
            record.DeviceType,
            view.Availability.ToString(),
            record.RoomId,
            record.RoomName,
            null,
            null,
            null,
            shown.CapturedAtUtc,
            shown.LastSeenAtUtc,
            DeviceFreshnessLabel.Compute(view.Availability, shown.LastSeenAtUtc, home.Now, ttl, sessionLost),
            ParsePayload(shown.RawPayloadJson),
            capabilities.Any(capability => capability.IsControllable),
            capabilities,
            effective,
            DeviceProjection.MapUnmappedProperties(canonical?.Device.UnmappedProperties),
            CommandLogResponses.Of([], reading.FinishedCommands ?? [], home.Context.Senders),
            descriptor,
            DeviceProjection.BuildCanonicalState(canonical, descriptor),
            pluginTypeId,
            pluginDisplayName)
        {
            ActiveSourceId = view.ActiveSourceId,
            LocationSubject = home.Access.LocationSubjectOf(record.Id),
            Silent = DeviceFreshnessLabel.IsSilent(
                record.DeviceType, record.FreshnessTtlSecondsOverride, shown.CapturedAtUtc, home.Now, freshness),
            FreshnessTtlSecondsOverride = record.FreshnessTtlSecondsOverride,
            FreshnessTtlSecondsEffective = (int)ttl.TotalSeconds,
            RetiredAtUtc = record.RetiredAtUtc,
            BasicTilePreferences = DeviceService.MapBasicTilePreferences(record.BasicTilePreferences),
            ExcludeFromAverageTemperature = record.ExcludeFromAverageTemperature,
        };

        return home.Replacements[record.Id] switch
        {
            Replacement.Named named => response with { ReplacedByDeviceId = named.Id, ReplacedByFriendlyName = named.Name },
            Replacement.Removed => response with { ReplacementRemoved = true },
            Replacement.None or Replacement.Undisclosed => response,
            _ => throw new System.Diagnostics.UnreachableException(),
        };
    }

    private static CanonicalDeviceState? ReadCanonical(string? typedStateJson)
    {
        if (typedStateJson is null)
        {
            return null;
        }

        using var typedState = JsonDocument.Parse(typedStateJson);
        return CanonicalDeviceStateReader.ReadTypedState(typedState);
    }

    private static JsonElement? ParsePayload(string? rawPayloadJson) =>
        rawPayloadJson is null ? null : JsonSerializer.Deserialize<JsonElement>(rawPayloadJson);

    private sealed record VisibleDevice(DeviceRecord Record, EffectiveDeviceAccessResponse Access);

    private sealed record ComposableDevice(DeviceRecord Record, EffectiveDeviceAccessResponse Access, DeviceIngestView View);

    private sealed record Home(
        UserAccessContext Context,
        DateTimeOffset Now,
        PluginConfig Plugins,
        AccessState Access,
        IReadOnlySet<Guid> LostInstances,
        IReadOnlyDictionary<Guid, Replacement> Replacements);

    private sealed record ShownState(
        string? RawPayloadJson, string? TypedStateJson, DateTimeOffset? CapturedAtUtc, DateTimeOffset? LastSeenAtUtc)
    {
        public static ShownState Of(DeviceSourceFacts? active, DeviceReading reading)
        {
            var held = active is null ? null : reading.Sources.FirstOrDefault(state => state.SourceId == active.Id);
            return new ShownState(
                held?.RawPayloadJson,
                held?.TypedStateJson,
                held?.CapturedAtUtc ?? active?.StoredCapturedAtUtc,
                new[] { active?.StoredLastSeenAtUtc, held?.CapturedAtUtc }.Max());
        }
    }

    private abstract record Replacement
    {
        private Replacement()
        {
        }

        public sealed record None : Replacement;

        public sealed record Named(Guid Id, string Name) : Replacement;

        public sealed record Removed : Replacement;

        public sealed record Undisclosed : Replacement;
    }
}
