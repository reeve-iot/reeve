using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceControlAccessTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private static readonly Guid LinkedUser = Guid.Parse("00000000-0000-0000-0000-0000000000e7");
    private static readonly Guid OwnedLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherClimateId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid OtherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");

    private static (PluginDeviceControlAccess Wrapper, IDeviceService Svc) Build(PluginDeviceTypeScope scope)
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        index.Upsert("0xotherclimate", new OwnedDevice(Other, OtherClimateId, "climate"));
        index.Upsert("0xotherlock", new OwnedDevice(Other, OtherLockId, "lock"));
        var svc = Substitute.For<IDeviceService>();
        var wrapper = new PluginDeviceControlAccess(Me, SystemUser, scope, index, svc);
        return (wrapper, svc);
    }

    private static CanonicalDeviceCommandRequest Cmd() =>
        new(DeviceType.Switch, new[] { new DeviceCommandValue("switch.isOn", CapabilityKind.Toggle, BoolValue: true) });

    private static DeviceCommandResponse Ok(Guid deviceId) =>
        new(Guid.NewGuid(), deviceId, "switch.isOn", "Completed", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task SendCanonicalCommand_actuates_own_device_of_disallowed_type()
    {
        var (wrapper, svc) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.SendCanonicalCommandAsync(SystemUser, OwnedLockId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Ok(OwnedLockId));

        var resp = await wrapper.SendCanonicalCommandAsync(OwnedLockId, Cmd(), CancellationToken.None);

        resp.Should().NotBeNull();
        await svc.Received(1).SendCanonicalCommandAsync(SystemUser, OwnedLockId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendCanonicalCommand_actuates_other_device_of_allowed_type()
    {
        var (wrapper, svc) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.SendCanonicalCommandAsync(SystemUser, OtherClimateId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Ok(OtherClimateId));

        var resp = await wrapper.SendCanonicalCommandAsync(OtherClimateId, Cmd(), CancellationToken.None);

        resp.Should().NotBeNull();
        await svc.Received(1).SendCanonicalCommandAsync(SystemUser, OtherClimateId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendCanonicalCommand_denies_other_device_of_disallowed_type_and_never_invokes_service()
    {
        var (wrapper, svc) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));

        var act = async () => await wrapper.SendCanonicalCommandAsync(OtherLockId, Cmd(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginPermissionDeniedException>()
            .Where(e => e.Code == PluginPermissions.DevicesControl);
        await svc.DidNotReceive().SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PerUser_command_denies_other_device_of_disallowed_type_and_never_invokes_service()
    {
        var (wrapper, svc) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));

        var act = async () => await wrapper.SendCanonicalCommandForUserAsync(LinkedUser, OtherLockId, Cmd(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginPermissionDeniedException>()
            .Where(e => e.Code == PluginPermissions.DevicesControl);
        await svc.DidNotReceive().SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PerUser_command_actuates_other_device_of_allowed_type_as_the_linked_user()
    {
        var (wrapper, svc) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.SendCanonicalCommandAsync(LinkedUser, OtherClimateId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Ok(OtherClimateId));

        var resp = await wrapper.SendCanonicalCommandForUserAsync(LinkedUser, OtherClimateId, Cmd(), CancellationToken.None);

        resp.Should().NotBeNull();
        await svc.Received(1).SendCanonicalCommandAsync(LinkedUser, OtherClimateId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        await svc.DidNotReceive().SendCanonicalCommandAsync(SystemUser, Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }
}
