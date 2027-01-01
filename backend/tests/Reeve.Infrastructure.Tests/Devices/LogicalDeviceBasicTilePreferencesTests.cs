using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using ContractVisibility = Reeve.Contracts.Devices.BasicTileVisibility;
using ContractPresentation = Reeve.Contracts.Devices.BasicTilePresentation;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class LogicalDeviceBasicTilePreferencesTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-21T12:00:00Z");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);
    private readonly ILogicalDeviceRealtimeNotifier notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
    private readonly Guid managerId = Guid.NewGuid();
    private readonly Guid switchId = Guid.NewGuid();
    private readonly Guid vacuumId = Guid.NewGuid();
    private readonly LogicalDeviceService service;

    public LogicalDeviceBasicTilePreferencesTests()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", Reeve.Contracts.Devices.Canonical.CapabilityKind.Channel, Controllable: true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
            }]);
        AddDevice(switchId, "Switch", JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options));
        AddDevice(vacuumId, "Vacuum", null);
        db.SaveChanges();

        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(managerId);
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var authz = Substitute.For<IAuthorizationService>();
        authz.GetPermissionCodesAsync(managerId, Arg.Any<CancellationToken>()).Returns([PermissionCodes.DevicesManage]);
        authz.GetEffectiveDeviceAccessAsync(managerId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "RolePermissions", null));
        service = new LogicalDeviceService(
            db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), new TestClock(Now), notifier,
            NullLogger<LogicalDeviceService>.Instance, accessor, authz,
            Substitute.For<IDeviceModelAlerts>(), Substitute.For<ISourceRemovalNotifier>(), Substitute.For<IWorkflowDraftRewriter>(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db));
    }

    public void Dispose() => db.Dispose();

    private void AddDevice(Guid id, string deviceType, JsonDocument? descriptor)
    {
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{id:N}", deviceType, null, Now);
        db.LogicalDevices.Add(new LogicalDevice(id, deviceType, $"Device {id:N}", null, source, Now));
        if (descriptor is not null)
            db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now, capabilityDescriptorJson: descriptor));
    }

    private static BasicTilePreferencesDto Preferences(string quickAction, BasicTileStateLineDto? stateLine = null, ContractPresentation presentsAs = ContractPresentation.Auto) =>
        new(quickAction, stateLine ?? BasicTileStateLineDto.Auto, ContractVisibility.Shown) { PresentsAs = presentsAs };

    [Fact]
    public async Task A_member_of_a_channel_other_than_its_power_is_refused()
    {
        var quickAction = () => service.SetBasicTilePreferencesAsync(switchId, Preferences("switch.channels[0].brightness"));
        var stateLine = () => service.SetBasicTilePreferencesAsync(
            switchId, Preferences("auto", BasicTileStateLineDto.FromKeys(["switch.channels[0].brightness"])));

        await quickAction.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
        await stateLine.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }

    [Fact]
    public async Task A_quick_action_the_device_declares_is_stored_and_announced()
    {
        await service.SetBasicTilePreferencesAsync(switchId, Preferences("switch.channels[1].isOn", BasicTileStateLineDto.FromKeys(["switch.channels[0].isOn"])));

        var stored = (await db.LogicalDevices.SingleAsync(device => device.Id == switchId)).BasicTilePreferences;
        stored.Should().NotBeNull();
        stored!.QuickAction.Should().Be("switch.channels[1].isOn");
        stored.StateLine.Should().Equal("switch.channels[0].isOn");
        await notifier.Received(1).NotifyLogicalDeviceChangedAsync(Arg.Any<LogicalDeviceChangedEvent>(), Arg.Any<CancellationToken>());
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "devices.basic_tile_preferences.updated");
    }

    [Fact]
    public async Task An_offline_device_still_accepts_what_it_declared_and_refuses_the_rest()
    {
        var device = await db.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == switchId);
        device.RecordSourceHealth(device.Sources.Single().Id, Reeve.Domain.Entities.SourceHealth.Offline, Now);
        await db.SaveChangesAsync();

        await service.SetBasicTilePreferencesAsync(
            switchId, Preferences("switch.channels[1].isOn", BasicTileStateLineDto.FromKeys(["switch.channels[0].isOn"])));
        var undeclared = () => service.SetBasicTilePreferencesAsync(switchId, Preferences("switch.channels[7].isOn"));

        await undeclared.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
        (await db.LogicalDevices.SingleAsync(found => found.Id == switchId)).BasicTilePreferences!.QuickAction
            .Should().Be("switch.channels[1].isOn");
    }

    [Fact]
    public async Task A_quick_action_the_device_does_not_declare_is_rejected_and_nothing_is_stored()
    {
        var act = () => service.SetBasicTilePreferencesAsync(switchId, Preferences("switch.channels[7].isOn"));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
        (await db.LogicalDevices.SingleAsync(device => device.Id == switchId)).BasicTilePreferences.Should().BeNull();
    }

    [Fact]
    public async Task A_state_line_key_the_device_does_not_declare_is_rejected()
    {
        var act = () => service.SetBasicTilePreferencesAsync(switchId, Preferences("auto", BasicTileStateLineDto.FromKeys(["switch.channels[9].isOn"])));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }

    [Fact]
    public async Task A_device_without_a_descriptor_accepts_only_the_automatic_quick_actions()
    {
        await service.SetBasicTilePreferencesAsync(vacuumId, Preferences("none"));

        var act = () => service.SetBasicTilePreferencesAsync(vacuumId, Preferences("vacuum.start"));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }

    [Theory]
    [InlineData(ContractPresentation.Light)]
    [InlineData(ContractPresentation.Outlet)]
    public async Task A_vacuum_cannot_be_presented_as_a_light_or_an_outlet(ContractPresentation presentsAs)
    {
        var act = () => service.SetBasicTilePreferencesAsync(vacuumId, Preferences("auto", presentsAs: presentsAs));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }

    [Fact]
    public async Task A_switch_can_be_presented_as_a_light()
    {
        await service.SetBasicTilePreferencesAsync(switchId, Preferences("auto", presentsAs: ContractPresentation.Light));

        (await db.LogicalDevices.SingleAsync(device => device.Id == switchId)).BasicTilePreferences!.PresentsAs
            .Should().Be(Reeve.Domain.Entities.BasicTilePresentation.Light);
    }

    [Fact]
    public async Task Preferences_without_a_state_line_are_rejected()
    {
        var act = () => service.SetBasicTilePreferencesAsync(switchId, new BasicTilePreferencesDto("auto", null!, ContractVisibility.Shown));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }

    [Fact]
    public async Task Preferences_the_domain_refuses_are_rejected_as_preferences()
    {
        var act = () => service.SetBasicTilePreferencesAsync(switchId, Preferences(string.Empty));

        await act.Should().ThrowAsync<BasicTilePreferencesRejectedException>();
    }
}
