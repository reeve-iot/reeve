using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceReadAccessTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private static readonly Guid LinkedUser = Guid.Parse("00000000-0000-0000-0000-0000000000e7");

    private static readonly Guid OwnedLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherClimateId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid OtherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");

    private static EffectiveDeviceAccessResponse Access(Guid id) =>
        new(id, CanView: true, CanControl: true, ResolutionSource: "system", OverrideMode: null);

    private static TypedDeviceSummaryResponse Summary(Guid id, string externalId, string type) =>
        new(id, externalId, $"dev-{externalId}", type, "Online", null, null, null, null, null, null, null, "fresh", true,
            Access(id), Array.Empty<UnmappedPropertyResponse>());

    private static (PluginDeviceReadAccess Wrapper, IDeviceService Svc, PluginDeviceOwnershipIndex Index) Build(PluginDeviceTypeScope scope)
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        owned.Own("0xotherclimate", new OwnedDevice(Other, OtherClimateId, "climate"));
        owned.Own("0xotherlock", new OwnedDevice(Other, OtherLockId, "lock"));

        var svc = Substitute.For<IDeviceService>();
        svc.GetTypedDevicesAsync(SystemUser, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Summary(OwnedLockId, "0xownedlock", "lock"),
            Summary(OtherClimateId, "0xotherclimate", "climate"),
            Summary(OtherLockId, "0xotherlock", "lock"),
        });

        var wrapper = new PluginDeviceReadAccess(Me, SystemUser, scope, index, svc,
            stateFeed: Substitute.For<IDeviceStateFeed>(),
            typedStateFeed: Substitute.For<ITypedDeviceStateFeed>(),
            deviceMetadata: Substitute.For<IPluginDeviceMetadata>());
        return (wrapper, svc, index);
    }

    [Fact]
    public async Task List_returns_own_device_of_disallowed_type_plus_other_devices_of_allowed_type_only()
    {
        var (wrapper, _, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));

        var visible = await wrapper.GetVisibleDevicesAsync(CancellationToken.None);

        visible.Select(d => d.Id).Should().BeEquivalentTo(new[]
        {
            OwnedLockId,
            OtherClimateId,
        });
    }

    [Fact]
    public async Task GetDevice_returns_null_for_other_device_of_disallowed_type()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.GetTypedDeviceAsync(SystemUser, OtherLockId, Arg.Any<CancellationToken>())
            .Returns(DetailFor(OtherLockId, "0xotherlock", "lock"));

        var result = await wrapper.GetDeviceAsync(OtherLockId, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetDevice_returns_other_device_of_allowed_type()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.GetTypedDeviceAsync(SystemUser, OtherClimateId, Arg.Any<CancellationToken>())
            .Returns(DetailFor(OtherClimateId, "0xotherclimate", "climate"));

        var result = await wrapper.GetDeviceAsync(OtherClimateId, CancellationToken.None);

        result!.Id.Should().Be(OtherClimateId);
    }

    [Fact]
    public async Task GetDevice_returns_own_device_of_disallowed_type()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.GetTypedDeviceAsync(SystemUser, OwnedLockId, Arg.Any<CancellationToken>())
            .Returns(DetailFor(OwnedLockId, "0xownedlock", "lock"));

        var result = await wrapper.GetDeviceAsync(OwnedLockId, CancellationToken.None);

        result!.Id.Should().Be(OwnedLockId);
    }

    [Fact]
    public async Task AllTypes_scope_makes_all_other_devices_visible()
    {
        var (wrapper, _, _) = Build(PluginDeviceTypeScope.AllTypes);

        var visible = await wrapper.GetVisibleDevicesAsync(CancellationToken.None);

        visible.Select(d => d.Id).Should().BeEquivalentTo(new[] { OwnedLockId, OtherClimateId, OtherLockId });
    }

    [Fact]
    public async Task PerUser_list_still_drops_other_device_of_disallowed_type()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.GetTypedDevicesAsync(LinkedUser, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Summary(OwnedLockId, "0xownedlock", "lock"),
            Summary(OtherClimateId, "0xotherclimate", "climate"),
            Summary(OtherLockId, "0xotherlock", "lock"),
        });

        var visible = await wrapper.GetVisibleDevicesForUserAsync(LinkedUser, CancellationToken.None);

        await svc.Received(1).GetTypedDevicesAsync(LinkedUser, Arg.Any<CancellationToken>());
        visible.Select(d => d.Id).Should().BeEquivalentTo(new[] { OwnedLockId, OtherClimateId });
        visible.Select(d => d.Id).Should().NotContain(OtherLockId,
            "a per-user read must NOT bypass the device-type filter — that was the raw-bridge bypass");
    }

    [Fact]
    public async Task PerUser_bulk_drops_other_device_of_disallowed_type()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        var requested = new[] { OwnedLockId, OtherClimateId, OtherLockId };
        svc.GetTypedDevicesBulkAsync(LinkedUser, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                DetailFor(OwnedLockId, "0xownedlock", "lock"),
                DetailFor(OtherClimateId, "0xotherclimate", "climate"),
                DetailFor(OtherLockId, "0xotherlock", "lock"),
            });

        var result = await wrapper.GetVisibleDevicesForUserAsync(LinkedUser, requested, CancellationToken.None);

        await svc.Received(1).GetTypedDevicesBulkAsync(LinkedUser, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        result.Select(d => d.Id).Should().BeEquivalentTo(new[] { OwnedLockId, OtherClimateId });
        result.Select(d => d.Id).Should().NotContain(OtherLockId,
            "the out-of-scope other-plugin Lock must be dropped from a per-user bulk read too");
    }

    [Fact]
    public async Task PerUser_bulk_empty_ids_returns_empty_without_service_call()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.AllTypes);

        var result = await wrapper.GetVisibleDevicesForUserAsync(LinkedUser, Array.Empty<Guid>(), CancellationToken.None);

        result.Should().BeEmpty();
        await svc.DidNotReceive().GetTypedDevicesBulkAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Visible_devices_and_details_carry_what_the_host_answered()
    {
        var (wrapper, svc, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        svc.GetTypedDeviceAsync(SystemUser, OtherClimateId, Arg.Any<CancellationToken>())
            .Returns(DetailFor(OtherClimateId, "0xotherclimate", "climate"));

        var list = await wrapper.GetVisibleDevicesAsync(CancellationToken.None);
        var detail = await wrapper.GetDeviceAsync(OtherClimateId, CancellationToken.None);

        var climate = list.Single(d => d.Id == OtherClimateId);
        climate.SourceId.Should().Be("0xotherclimate");
        climate.FriendlyName.Should().Be("dev-0xotherclimate");
        climate.DeviceType.Should().Be("climate");
        detail!.SourceId.Should().Be("0xotherclimate");
        detail.FriendlyName.Should().Be("dev-0xotherclimate");
        detail.EffectiveAccess.DeviceId.Should().Be(OtherClimateId);
        detail.EffectiveAccess.CanControl.Should().BeTrue();
    }

    private static TypedDeviceDetailResponse DetailFor(Guid id, string externalId, string type) =>
        new(id, externalId, $"dev-{externalId}", type, "Online", null, null, null, null, null, null, null, "fresh",
            State: null, IsControllable: true, Capabilities: Array.Empty<DeviceCapabilityResponse>(),
            EffectiveAccess: Access(id), UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            RecentCommands: Array.Empty<DeviceCommandLogResponse>());
}
