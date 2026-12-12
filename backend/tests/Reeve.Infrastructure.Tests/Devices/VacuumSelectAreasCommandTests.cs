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

public sealed class VacuumSelectAreasCommandTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");

    [Fact]
    public async Task Asking_a_vacuum_to_clean_two_rooms_reaches_the_plugin_with_both()
    {
        var (service, plugin, deviceId) = VacuumUnderTest();

        await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuchnia", "Przedpokój" }),
            }),
            CancellationToken.None);

        var value = plugin.ReceivedCommands.Single().Values.Single();
        value.Kind.Should().Be(CapabilityKind.TokenSet);
        value.TokensValue.Should().Equal("Kuchnia", "Przedpokój");
    }

    [Fact]
    public async Task Asking_for_the_whole_home_is_an_empty_set_and_still_reaches_the_plugin()
    {
        var (service, plugin, deviceId) = VacuumUnderTest();

        await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", Array.Empty<string>()),
            }),
            CancellationToken.None);

        plugin.ReceivedCommands.Single().Values.Single().TokensValue.Should().BeEmpty();
    }

    [Fact]
    public async Task A_room_name_carrying_a_NUL_is_rejected_rather_than_failing_the_save()
    {
        var (service, _, deviceId) = VacuumUnderTest();

        var act = () => service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuch\0nia" }),
            }),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDeviceCommandException>();
    }

    [Fact]
    public async Task A_null_room_in_the_set_is_rejected_as_a_bad_command_not_a_500()
    {
        var (service, _, deviceId) = VacuumUnderTest();

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuchnia", null! }),
            }),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("*vacuum.selectedAreas*");
    }

    [Fact]
    public async Task A_room_the_device_does_not_offer_is_rejected()
    {
        var (service, _, deviceId) = VacuumUnderTest();

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Strych" }),
            }),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("*Strych*");
    }

    [Fact]
    public async Task A_set_carrying_more_rooms_than_any_home_has_is_rejected()
    {
        var (service, _, deviceId) = VacuumUnderTest();
        var tooMany = Enumerable.Range(0, 300).Select(i => $"Room {i}").ToArray();

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", tooMany),
            }),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("*at most*");
    }

    [Fact]
    public async Task A_command_for_an_instance_of_a_pool_another_replica_hosts_is_refused_with_the_name_of_the_host()
    {
        var refusals = FixedPoolHostRefusals.Never();
        var (service, plugin, deviceId) = VacuumUnderTest(refusals, instanceRunsHere: false);
        refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuchnia" }),
            }),
            CancellationToken.None);

        var refused = (await act.Should().ThrowAsync<InvalidDeviceCommandException>()).Which;
        refused.Code.Should().Be("not_pool_host");
        refused.Message.Should().Contain("hosted by replica 'reeve-1'");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_for_an_instance_that_is_not_running_and_is_hosted_here_keeps_its_plain_refusal()
    {
        var (service, _, deviceId) = VacuumUnderTest(instanceRunsHere: false);

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Vacuum, new[]
            {
                DeviceCommandValue.TokenSet("vacuum.selectedAreas", new[] { "Kuchnia" }),
            }),
            CancellationToken.None);

        var refused = (await act.Should().ThrowAsync<InvalidDeviceCommandException>()).Which;
        refused.Code.Should().BeNull();
        refused.Message.Should().Be("The plugin instance for this device is not running.");
    }

    private static (DeviceService Service, RecordingPlugin Plugin, Guid DeviceId) VacuumUnderTest(
        FixedPoolHostRefusals? refusals = null, bool instanceRunsHere = true)
    {
        var db = CreateDb();
        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", "Vacuum", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Vacuum", "Dreame X50", roomId: null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, rawPayloadJson: null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(DeviceType.Vacuum, new[]
                {
                    new CapabilityAvailability(
                        "vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas",
                        AllowedTokens: new[] { "Kuchnia", "Salon", "Przedpokój" }),
                }),
                CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();

        var plugin = new RecordingPlugin();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(instanceRunsHere ? plugin : null);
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
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: refusals ?? FixedPoolHostRefusals.Never());

        return (service, plugin, deviceId);
    }

    private static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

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
