using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceCommandValueValidationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");

    private static readonly CapabilityAvailability[] LightCapabilities =
    [
        new("light.isOn", CapabilityKind.Toggle, Controllable: true, Label: "On"),
        new("light.brightness", CapabilityKind.Number, Controllable: true, Label: "Brightness"),
        new("light.color", CapabilityKind.Color, Controllable: true, Label: "Color"),
    ];

    private static readonly CapabilityAvailability[] SwitchCapabilities =
    [
        new("switch.powerOnBehavior", CapabilityKind.Enum, Controllable: true, Label: "Power on", AllowedTokens: new[] { "on", "off", "previous" }),
    ];

    [Fact]
    public async Task A_color_command_without_a_color_is_rejected_and_one_with_a_color_reaches_the_plugin()
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Light, "Light", LightCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Color("light.color", null!));
        await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();

        await Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(10, 20, 30)));
        plugin.ReceivedCommands.Should().ContainSingle();
    }

    [Fact]
    public async Task An_enum_command_without_a_token_is_rejected()
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Switch, "Switch", SwitchCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Switch, DeviceCommandValue.Enum("switch.powerOnBehavior", null!));

        await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task An_enum_token_the_device_does_not_offer_is_rejected_and_an_offered_one_reaches_the_plugin()
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Switch, "Switch", SwitchCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Switch, DeviceCommandValue.Enum("switch.powerOnBehavior", "sideways"));
        (await act.Should().ThrowAsync<InvalidDeviceCommandException>()).Which.Code.Should().Be(Reeve.Contracts.Devices.DeviceModelFindingCodes.CapabilityValueDomainChanged);
        plugin.ReceivedCommands.Should().BeEmpty();

        await Send(service, deviceId, DeviceType.Switch, DeviceCommandValue.Enum("switch.powerOnBehavior", "previous"));
        plugin.ReceivedCommands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task A_number_that_is_not_finite_is_rejected(double number)
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Light, "Light", LightCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Number("light.brightness", number));

        await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_number_outside_the_range_of_the_capability_is_rejected_and_one_inside_it_reaches_the_plugin()
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Light, "Light", LightCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Number("light.brightness", 100000));
        (await act.Should().ThrowAsync<InvalidDeviceCommandException>()).Which.Code.Should().Be(Reeve.Contracts.Devices.DeviceModelFindingCodes.CapabilityValueDomainChanged);
        plugin.ReceivedCommands.Should().BeEmpty();

        await Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Number("light.brightness", 50));
        plugin.ReceivedCommands.Should().ContainSingle();
    }

    [Fact]
    public async Task A_value_of_a_different_kind_than_the_capability_expects_is_rejected()
    {
        var (service, plugin, deviceId) = DeviceUnderTest(DeviceType.Light, "Light", LightCapabilities);

        var act = () => Send(service, deviceId, DeviceType.Light, DeviceCommandValue.Toggle("light.brightness", true));

        await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    private static Task Send(DeviceService service, Guid deviceId, DeviceType type, DeviceCommandValue value) =>
        service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId, new CanonicalDeviceCommandRequest(type, new[] { value }), CancellationToken.None);

    private static (DeviceService Service, RecordingPlugin Plugin, Guid DeviceId) DeviceUnderTest(
        DeviceType type, string logicalType, CapabilityAvailability[] capabilities)
    {
        var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);
        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", logicalType, "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, logicalType, "Device", roomId: null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, rawPayloadJson: null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(type, capabilities), CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();

        var plugin = new RecordingPlugin();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var deviceAuthz = new AuthorizationService(db, HomeConfigs.Over(db), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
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
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceService>.Instance, sessionLoss: TestSessionLoss.None());

        return (service, plugin, deviceId);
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

    private sealed class RecordingPlugin : IInputPlugin
    {
        public List<DeviceCommand> ReceivedCommands { get; } = [];

        public bool SupportsTypedCommands => true;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ReceivedCommands.Add(command);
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
