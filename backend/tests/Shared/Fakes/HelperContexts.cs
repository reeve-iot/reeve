using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Tests.Shared;

internal static class HelperContexts
{
    public static HelperEvaluationContextBuilder Builder(
        IServiceScopeFactory scopes,
        ISystemClock clock,
        IFeatureConfig<HomeConfig>? homeConfig = null,
        ILiveDeviceStates? liveStates = null)
    {
        var devices = new StoredDeviceView(scopes);
        return new HelperEvaluationContextBuilder(
            clock, homeConfig ?? HomeConfigs.Default, devices, IngestViews(scopes, clock, devices),
            liveStates ?? new FakeLiveDeviceStates(scopes),
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()));
    }

    public static IConfigView<DeviceState> Devices(IServiceScopeFactory scopes) => new StoredDeviceView(scopes);

    public static IConfigView<HelperState> Helpers(IServiceScopeFactory scopes) => new StoredHelperView(scopes);

    public static HelperResolver Resolver(
        IServiceScopeFactory scopes,
        ILiveHelperValues? values = null,
        IConfigView<HelperState>? helpers = null,
        IConfigView<DeviceState>? devices = null) =>
        new(
            scopes, values ?? new FakeLiveHelperValues(scopes), helpers ?? new FakeConfigView<HelperState>(),
            devices ?? new FakeConfigView<DeviceState>(), NullLogger<HelperResolver>.Instance);

    public static DeviceIngestViewCache IngestViews(IServiceScopeFactory scopes, ISystemClock clock) =>
        IngestViews(scopes, clock, new StoredDeviceView(scopes));

    private static DeviceIngestViewCache IngestViews(
        IServiceScopeFactory scopes, ISystemClock clock, IConfigView<DeviceState> devices) => new(
        async (id, cancellationToken) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            return await DeviceIngestView.LoadAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), id, cancellationToken);
        },
        clock,
        devices);

    private sealed class StoredDeviceView(IServiceScopeFactory scopes) : IConfigView<DeviceState>
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public DeviceState? TryGet()
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var devices = database.LogicalDevices.AsNoTracking().Include(device => device.Sources).ToList();
            var rooms = database.Rooms.AsNoTracking().ToDictionary(room => room.Id, room => room.Name);
            return DeviceState.Load([.. devices.Select(device => new DeviceRow(
                device.Id,
                device.FriendlyName,
                device.DeviceType,
                device.RetiredAtUtc,
                [.. device.Sources.Select(source => new SourceRow(
                    source.Id, source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType))],
                device.FailoverPolicy,
                device.CriticalCapabilityKeysJson,
                device.FreshnessTtlSecondsOverride,
                RoomName: device.RoomId is { } room ? rooms.GetValueOrDefault(room) : null,
                RoomId: device.RoomId))]);
        }
    }

    private sealed class StoredHelperView(IServiceScopeFactory scopes) : IConfigView<HelperState>
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public HelperState? TryGet()
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return HelperState.Load(
                [.. database.Helpers.AsNoTracking().AsEnumerable().Select(helper => new HelperRow(
                    helper.Id, helper.Name, helper.AttachedToLogicalDeviceId, Type: helper.Type,
                    ResultType: helper.ResultType, DisplayName: helper.DisplayName))],
                []);
        }
    }
}
