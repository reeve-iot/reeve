using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceCameraPtzSignalTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");

    [Theory]
    [InlineData("camera.pan", 40.0)]
    [InlineData("camera.tilt", 10.0)]
    [InlineData("camera.zoom", 55.0)]
    public async Task A_numeric_ptz_command_opens_the_window_before_the_plugin_is_called(string key, double value)
    {
        var world = CameraUnderTest();

        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.Number(key, value) }),
            CancellationToken.None);

        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Fact]
    public async Task A_preset_command_opens_the_window_before_the_plugin_is_called()
    {
        var world = CameraUnderTest();

        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.OpenEnum("camera.ptzPreset", "door") }),
            CancellationToken.None);

        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Fact]
    public async Task A_command_that_moves_nothing_leaves_the_window_alone()
    {
        var world = CameraUnderTest();

        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.Toggle("camera.statusLight", true) }),
            CancellationToken.None);

        world.Journal.Should().Equal("dispatch");
    }

    [Theory]
    [InlineData("camera.privacyShutter")]
    [InlineData("camera.livestreamPrivacy")]
    [InlineData("camera.recordingPrivacy")]
    public async Task A_privacy_command_opens_the_window(string key)
    {
        var world = CameraUnderTest();
        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.Toggle(key, true) }),
            CancellationToken.None);
        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Theory]
    [InlineData("camera.imageFlipHorizontal")]
    [InlineData("camera.imageFlipVertical")]
    [InlineData("camera.imageRotation")]
    public async Task An_image_orientation_command_opens_the_window(string key)
    {
        var world = CameraUnderTest();
        var value = key == "camera.imageRotation"
            ? DeviceCommandValue.Number(key, 90)
            : DeviceCommandValue.Toggle(key, true);
        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { value }),
            CancellationToken.None);
        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Theory]
    [InlineData("camera.nightVision")]
    [InlineData("camera.nightVisionIllumination")]
    public async Task A_night_vision_command_opens_the_window(string key)
    {
        var world = CameraUnderTest();
        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.Enum(key, "on") }),
            CancellationToken.None);
        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Fact]
    public async Task A_ptz_value_in_a_batch_with_another_still_opens_the_window_once()
    {
        var world = CameraUnderTest();

        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[]
            {
                DeviceCommandValue.Toggle("camera.privacyShutter", false),
                DeviceCommandValue.Number("camera.pan", 10),
                DeviceCommandValue.Number("camera.tilt", 10),
            }),
            CancellationToken.None);

        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
    }

    [Fact]
    public async Task A_command_to_a_device_that_is_not_a_camera_never_touches_the_window()
    {
        var world = LightUnderTest();

        await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Light, new[] { DeviceCommandValue.Toggle("light.isOn", true) }),
            CancellationToken.None);

        world.Journal.Should().Equal("dispatch");
    }

    [Fact]
    public async Task A_window_that_cannot_be_written_is_logged_and_the_command_still_goes_out()
    {
        var world = CameraUnderTest(windowFails: true);

        var response = await world.Service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), world.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Camera, new[] { DeviceCommandValue.Number("camera.pan", 40) }),
            CancellationToken.None);

        world.Journal.Should().Equal($"window:{world.DeviceId}", "dispatch");
        world.Logger.Warnings.Should().Be(1);
        response.Status.Should().Be("Accepted");
    }

    private static World CameraUnderTest(bool windowFails = false) => Build(
        DeviceType.Camera,
        new[]
        {
            new CapabilityAvailability("camera.pan", CapabilityKind.Number, Controllable: true, Label: "Pan"),
            new CapabilityAvailability("camera.tilt", CapabilityKind.Number, Controllable: true, Label: "Tilt"),
            new CapabilityAvailability("camera.zoom", CapabilityKind.Number, Controllable: true, Label: "Zoom", Min: 0, Max: 100),
            new CapabilityAvailability("camera.ptzPreset", CapabilityKind.OpenEnum, Controllable: true, Label: "Preset"),
            new CapabilityAvailability("camera.privacyShutter", CapabilityKind.Toggle, Controllable: true, Label: "Privacy shutter"),
            new CapabilityAvailability("camera.livestreamPrivacy", CapabilityKind.Toggle, Controllable: true, Label: "Livestream privacy"),
            new CapabilityAvailability("camera.recordingPrivacy", CapabilityKind.Toggle, Controllable: true, Label: "Recording privacy"),
            new CapabilityAvailability("camera.imageFlipHorizontal", CapabilityKind.Toggle, Controllable: true, Label: "Flip horizontal"),
            new CapabilityAvailability("camera.imageFlipVertical", CapabilityKind.Toggle, Controllable: true, Label: "Flip vertical"),
            new CapabilityAvailability("camera.imageRotation", CapabilityKind.Number, Controllable: true, Label: "Rotation", Min: 0, Max: 359),
            new CapabilityAvailability("camera.nightVision", CapabilityKind.Enum, Controllable: true, Label: "Night vision"),
            new CapabilityAvailability("camera.nightVisionIllumination", CapabilityKind.Enum, Controllable: true, Label: "Night vision illumination"),
            new CapabilityAvailability("camera.statusLight", CapabilityKind.Toggle, Controllable: true, Label: "Status light"),
        },
        windowFails);

    private static World LightUnderTest() => Build(
        DeviceType.Light,
        new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, Label: "On") },
        windowFails: false);

    private static World Build(DeviceType type, IReadOnlyList<CapabilityAvailability> capabilities, bool windowFails)
    {
        var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);
        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", type.ToString(), "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, type.ToString(), "Under test", roomId: null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, rawPayloadJson: null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(type, capabilities), CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();

        var journal = new List<string>();
        var plugin = new RecordingPlugin(journal);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var deviceAuthz = new AuthorizationService(db, HomeConfigs.Over(db), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var logger = new CountingLogger();
        var service = new DeviceService(
            db,
            clock,
            manager,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new DomainMetrics(new NoOpMeterFactory()),
            Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(db, Substitute.For<IMemoryCache>(), deviceAuthz, deviceAccessor),
            ptzQuietWindow: new RecordingWindow(journal, windowFails),
            logger: logger, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());

        return new World(service, deviceId, journal, logger);
    }

    private sealed record World(DeviceService Service, Guid DeviceId, List<string> Journal, CountingLogger Logger);

    private sealed class RecordingWindow(List<string> journal, bool fails) : ICameraPtzQuietWindow
    {
        public Task SignalAsync(Guid cameraId, CancellationToken cancellationToken)
        {
            journal.Add($"window:{cameraId}");
            return fails ? Task.FromException(new InvalidOperationException("redis is down")) : Task.CompletedTask;
        }

        public Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A command moves the camera now; it has no observed-at.");
    }

    private sealed class CountingLogger : ILogger<DeviceService>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
            {
                meter.Dispose();
            }
        }
    }

    private sealed class RecordingPlugin(List<string> journal) : IInputPlugin
    {
        public bool SupportsTypedCommands => true;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            journal.Add("dispatch");
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The canonical path must not route through the raw overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, Now);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
