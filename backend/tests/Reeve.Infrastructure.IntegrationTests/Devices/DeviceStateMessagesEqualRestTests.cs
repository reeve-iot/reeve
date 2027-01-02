using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Infrastructure.IntegrationTests.Plugins;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceStateMessagesEqualRestTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private static readonly DateTimeOffset Later = DeviceRows.Start.AddMinutes(1);

    private readonly List<DeviceStateChangedEvent> ofDevice = [];
    private readonly List<DeviceSourceStateChangedEvent> ofSource = [];

    [Fact]
    public async Task A_report_of_the_active_source_pushes_what_REST_answers()
    {
        var lamp = await SeedLampAsync();
        await using var provider = Services(Notifier());

        await AtAsync(Later, () => ReportAsync(provider, lamp.Main, brightness: 70, level: 70));

        var message = ofDevice.Should().ContainSingle().Subject;
        var detail = await DetailAsync(lamp.Main);
        SameAsRest(message, detail, await SummaryAsync(lamp.Main));
        message.CapturedAtUtc.Should().Be(detail.CapturedAtUtc!.Value);
        message.DeviceSourceId.Should().Be(lamp.Main.SourceId);
        message.SourceCanonicalState.Should().BeEquivalentTo(detail.CanonicalState);
        Raw(message.SourceState).Should().Be(Raw(detail.State));
        ofSource.Should().BeEmpty();
    }

    [Fact]
    public async Task A_report_of_a_backup_source_pushes_what_REST_answers_for_that_source()
    {
        var lamp = await SeedLampAsync();
        await using var provider = Services(Notifier());

        await AtAsync(Later, () => ReportAsync(provider, lamp.Backup, brightness: 30, level: 30));

        var message = ofSource.Should().ContainSingle().Subject;
        var detail = await SourceDetailAsync(lamp.Backup);
        message.DeviceSourceId.Should().Be(lamp.Backup.SourceId);
        Raw(message.State).Should().Be(Raw(detail.State));
        message.CanonicalState.Should().BeEquivalentTo(detail.CanonicalState);
        message.CapturedAtUtc.Should().Be(detail.CapturedAtUtc!.Value);
        message.LastSeenAtUtc.Should().Be(detail.LastSeenAtUtc);
        message.Freshness.Should().Be(detail.Freshness);
        ofDevice.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_declaration_pushes_what_REST_answers()
    {
        var lamp = await SeedLampAsync();
        await using var provider = Services(Notifier());
        await AtAsync(Later, () => ReportAsync(provider, lamp.Main, brightness: 70, level: 70));
        ofDevice.Clear();
        var declaredAt = Later.AddMinutes(1);

        await AtAsync(declaredAt, async () =>
        {
            await using var sink = Sink(provider, lamp.Main);
            await sink.DeviceCapabilitiesChangedAsync(
                lamp.Main.ExternalId,
                new CapabilityAvailabilityDescriptor(DeviceType.Light, [.. TestLamps.Descriptor().Capabilities.Take(2)]),
                CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        });

        var message = ofDevice.Should().ContainSingle().Subject;
        SameAsRest(message, await DetailAsync(lamp.Main), await SummaryAsync(lamp.Main));
        message.CapturedAtUtc.Should().Be(declaredAt);
    }

    [Fact]
    public async Task A_switch_of_the_active_source_pushes_what_REST_answers()
    {
        var lamp = await SeedLampAsync();
        await using var provider = Services(Notifier());
        await AtAsync(Later, () => ReportAsync(provider, lamp.Backup, brightness: 30, level: 30));
        await TakeOfflineAsync(lamp.Main, Later);

        await provider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync([lamp.Main.DeviceId]);

        var message = ofDevice.Should().ContainSingle().Subject;
        var detail = await DetailAsync(lamp.Main);
        SameAsRest(message, detail, await SummaryAsync(lamp.Main));
        message.DeviceSourceId.Should().Be(lamp.Backup.SourceId);
        message.CanonicalState!["light.brightness"]!.Number.Should().Be(30);
    }

    [Fact]
    public async Task A_switch_to_a_source_without_a_session_reads_stale_like_REST()
    {
        var lamp = await SeedLampAsync();
        var presence = Substitute.For<IAdapterSessionPresence>();
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), lamp.Backup.PluginInstanceId, Arg.Any<CancellationToken>())
            .Returns(AdapterSessionReading.Absent);
        var lost = new SessionLossReader(
            presence, new SettableConfigView<DeploymentState>(DeploymentStates.Of()), NullLogger<SessionLossReader>.Instance);
        await using var provider = Services(Notifier(), lost);
        await TakeOfflineAsync(lamp.Main, DeviceRows.Start);

        await provider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync([lamp.Main.DeviceId]);

        var message = ofDevice.Should().ContainSingle().Subject;
        message.Freshness.Should().Be("stale");
        (await DetailAsync(lamp.Main, lost)).Freshness.Should().Be("stale");
    }

    [Fact]
    public async Task A_location_report_pushes_what_REST_answers()
    {
        var userId = await world.SeedMemberAsync();
        var home = HomeConfigs.Of(HomeConfigs.Default.TryGet()! with { Latitude = 50, Longitude = 19, RadiusMeters = 100 });
        await using var database = world.Database();
        var rig = new GeofenceFireRig(userId);
        var service = new LocationService(
            database, Notifier(), new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            rig, rig, new StoredGeofences(database), world.Clock, home, NullLogger<LocationService>.Instance, world.States);
        await service.UpdateLocationAsync(userId, null, Fix(50));

        await AtAsync(Later, () => service.UpdateLocationAsync(userId, null, Fix(51)));

        var message = ofDevice.Should().ContainSingle().Subject;
        var reporter = new SeededDevice(message.DeviceId, message.DeviceSourceId!.Value, Guid.Empty, string.Empty, string.Empty);
        var detail = await DetailAsync(reporter, userId: userId);
        var summary = await SummaryAsync(reporter, userId);
        Raw(message.State).Should().Be(Raw(detail.State));
        Raw(message.SourceState).Should().Be(Raw(detail.State));
        message.DeviceType.Should().Be(detail.DeviceType);
        message.LastSeenAtUtc.Should().Be(detail.LastSeenAtUtc);
        message.Freshness.Should().Be(detail.Freshness);
        message.Silent.Should().Be(summary.Silent);
        message.CanonicalState.Should().BeNull();
        detail.CanonicalState.Should().BeNullOrEmpty();
    }

    private static UpdateUserLocationRequest Fix(double latitude) =>
        new(latitude, 19, null, 100, null, null, DeviceRows.Start, DeviceKind.Phone, "pocket");

    private static void SameAsRest(
        DeviceStateChangedEvent message, TypedDeviceDetailResponse detail, TypedDeviceSummaryResponse summary)
    {
        Raw(message.State).Should().Be(Raw(detail.State));
        message.CanonicalState.Should().BeEquivalentTo(detail.CanonicalState);
        message.DeviceType.Should().Be(detail.DeviceType);
        message.LastSeenAtUtc.Should().Be(detail.LastSeenAtUtc);
        message.Freshness.Should().Be(detail.Freshness);
        message.Silent.Should().Be(summary.Silent);
    }

    private static string? Raw(JsonElement? state) =>
        state is { } element ? JsonSerializer.Serialize(element) : null;

    private IDeviceRealtimeNotifier Notifier()
    {
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(ofDevice.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        notifier.NotifyDeviceSourceStateChangedAsync(Arg.Do<DeviceSourceStateChangedEvent>(ofSource.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return notifier;
    }

    private ServiceProvider Services(IDeviceRealtimeNotifier notifier, SessionLossReader? sessionLoss = null) =>
        world.InvalidatingServices(services =>
        {
            services.AddSingleton(notifier);
            if (sessionLoss is not null)
            {
                services.AddScoped(_ => sessionLoss);
            }

            services.AddActiveSourceSwitches();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddSingleton(Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton<Reeve.Application.Generations.IConfigView<Reeve.Application.Alerts.OpenAlertState>>(
                new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>());
            services.AddSingleton<TelemetryLastValues>();
        });

    private InfrastructureDeviceEventSink Sink(ServiceProvider provider, SeededDevice source) =>
        InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, source.PluginInstanceId, world.Clock, provider.GetRequiredService<IDeviceRealtimeNotifier>());

    private async Task ReportAsync(ServiceProvider provider, SeededDevice source, int brightness, int level)
    {
        await using var sink = Sink(provider, source);
        await sink.DeviceStateChangedAsync(
            source.ExternalId, TestLamps.Light(brightness: brightness), $$"""{"level":{{level}}}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
    }

    private async Task AtAsync(DateTimeOffset at, Func<Task> act)
    {
        var before = world.Clock.UtcNow;
        world.Clock.UtcNow = at;
        try
        {
            await act();
        }
        finally
        {
            world.Clock.UtcNow = before;
        }
    }

    private async Task<(SeededDevice Main, SeededDevice Backup)> SeedLampAsync()
    {
        await using var database = world.Database();
        var mainInstance = Guid.NewGuid();
        var backupInstance = Guid.NewGuid();
        database.SeedPluginInstance(mainInstance);
        database.SeedPluginInstance(backupInstance);
        var deviceId = Guid.NewGuid();
        var main = new DeviceSource(mainInstance, Guid.NewGuid().ToString("N"), "Light", "1.0", DeviceRows.Start);
        var backup = new DeviceSource(backupInstance, Guid.NewGuid().ToString("N"), "Light", "1.0", DeviceRows.Start);
        var device = new LogicalDevice(deviceId, "Light", "Lamp", null, main, DeviceRows.Start);
        device.AttachSource(backup, DeviceRows.Start);
        device.RecordSourceHealth(main.Id, SourceHealth.Online, DeviceRows.Start);
        device.RecordSourceHealth(backup.Id, SourceHealth.Online, DeviceRows.Start);
        device.RenameSourceChannel(main.Id, "light.isOn", "Ceiling", DeviceRows.Start);
        device.SetCriticalCapabilityKeys(["light.isOn"]);
        database.LogicalDevices.Add(device);
        database.DeviceCurrentStates.AddRange(StateOf(main.Id), StateOf(backup.Id));
        await database.SaveChangesAsync();
        return (
            new SeededDevice(deviceId, main.Id, mainInstance, main.ExternalId, "Lamp"),
            new SeededDevice(deviceId, backup.Id, backupInstance, backup.ExternalId, "Lamp"));
    }

    private static DeviceCurrentState StateOf(Guid sourceId) =>
        new(
            sourceId,
            JsonDocument.Parse("""{"level":10}"""),
            DeviceRows.Start,
            DeviceRows.Start,
            JsonDocument.Parse(LiveDeviceWorld.Json(TestLamps.Light(brightness: 10))),
            capabilityDescriptorJson: JsonDocument.Parse(LiveDeviceWorld.Json(TestLamps.Descriptor())));

    private async Task TakeOfflineAsync(SeededDevice source, DateTimeOffset at)
    {
        await using var database = world.Database();
        var device = await database.LogicalDevices.Include(found => found.Sources)
            .SingleAsync(found => found.Id == source.DeviceId);
        device.RecordSourceHealth(source.SourceId, SourceHealth.Offline, at);
        await database.SaveChangesAsync();
    }

    private async Task<TypedDeviceDetailResponse> DetailAsync(
        SeededDevice device, SessionLossReader? sessionLoss = null, Guid? userId = null)
    {
        var viewer = userId ?? await world.SeedMemberAsync();
        await using var database = world.Database();
        return await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States, sessionLoss)
            .GetTypedDeviceAsync(viewer, device.DeviceId);
    }

    private async Task<TypedDeviceSummaryResponse> SummaryAsync(SeededDevice device, Guid? userId = null)
    {
        var viewer = userId ?? await world.SeedMemberAsync();
        await using var database = world.Database();
        var devices = await world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States)
            .GetTypedDevicesAsync(viewer);
        return devices.Single(found => found.Id == device.DeviceId);
    }

    private async Task<PhysicalDeviceDetailResponse> SourceDetailAsync(SeededDevice source)
    {
        var viewer = await world.SeedMemberAsync();
        await using var database = world.Database();
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return await new PhysicalDeviceService(
                database, world.Clock, accessor, authorization,
                TestAccessContexts.Create(database, authorization, accessor),
                LiveDeviceWorld.Plugin(source).Manager, TestSessionLoss.None(), world.States, PluginViews.Over(database))
            .GetPhysicalDeviceAsync(viewer, source.SourceId);
    }
}
