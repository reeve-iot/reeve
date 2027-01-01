using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using BasicTilePresentation = Reeve.Contracts.Devices.BasicTilePresentation;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeProjectionTests
{
    [Fact]
    public void Accepted_status_off_the_real_device_path_maps_to_success()
    {
        var realSuccessStatus = CommandExecutionStatus.Accepted.ToString();
        realSuccessStatus.Should().Be("Accepted");

        var response = MakeResponse(realSuccessStatus, failureReason: null);
        var mapped = MatterBridgeProjection.ToCommandResponse("cid-1", response, durationMs: 12);

        mapped.Success.Should().BeTrue();
        mapped.Status.Should().Be("Accepted");
        mapped.ErrorCode.Should().BeNull();
        mapped.CorrelationId.Should().Be("cid-1");
        mapped.DurationMs.Should().Be(12);
    }

    [Fact]
    public void Failed_status_off_the_real_device_path_maps_to_failure_and_carries_the_reason()
    {
        var realFailureStatus = CommandExecutionStatus.Failed.ToString();
        realFailureStatus.Should().Be("Failed");

        var response = MakeResponse(realFailureStatus, failureReason: "plugin rejected the command");
        var mapped = MatterBridgeProjection.ToCommandResponse("cid-2", response, durationMs: null);

        mapped.Success.Should().BeFalse();
        mapped.Status.Should().Be("Failed");
        mapped.ErrorCode.Should().Be("Rejected");
        mapped.ErrorMessage.Should().Be("plugin rejected the command");
    }

    [Theory]
    [InlineData("Accepted", true)]
    [InlineData("Queued", true)]
    [InlineData("Completed", true)]
    [InlineData("Succeeded", true)]
    [InlineData("accepted", true)]
    [InlineData("Failed", false)]
    public void Accepted_set_is_exactly_the_spec_set(string status, bool expectedSuccess)
    {
        MatterBridgeProjection.IsAccepted(status).Should().Be(expectedSuccess);
    }

    [Fact]
    public void Pending_is_excluded_so_a_not_yet_dispatched_command_is_never_reported_as_accepted()
    {
        MatterBridgeProjection.IsAccepted(CommandExecutionStatus.Pending.ToString()).Should().BeFalse();
        MatterBridgeProjection.IsAccepted(CommandExecutionStatus.Succeeded.ToString()).Should().BeTrue();
        MatterBridgeProjection.IsAccepted(CommandExecutionStatus.TimedOut.ToString()).Should().BeFalse();
        MatterBridgeProjection.IsAccepted(null).Should().BeFalse();
    }

    [Fact]
    public void Coordinator_is_excluded_by_default_and_included_only_on_opt_in()
    {
        MatterBridgeProjection.IsEligibleType(DeviceType.Coordinator, exposeCoordinators: false).Should().BeFalse();
        MatterBridgeProjection.IsEligibleType(DeviceType.Coordinator, exposeCoordinators: true).Should().BeTrue();
    }

    [Fact]
    public void An_EV_charger_is_never_eligible_because_the_bridge_builds_no_endpoint_for_it()
    {
        MatterBridgeProjection.IsEligibleType(DeviceType.EvCharger, exposeCoordinators: false).Should().BeFalse();
        MatterBridgeProjection.IsEligibleType(DeviceType.EvCharger, exposeCoordinators: true).Should().BeFalse();
    }

    [Fact]
    public void Unknown_is_never_eligible_as_a_real_device()
    {
        MatterBridgeProjection.IsEligibleType(DeviceType.Unknown, exposeCoordinators: false).Should().BeFalse();
        MatterBridgeProjection.IsEligibleType(DeviceType.Unknown, exposeCoordinators: true).Should().BeFalse();
    }

    [Fact]
    public void Every_real_type_the_bridge_can_build_an_endpoint_for_is_eligible_by_default()
    {
        var eligible = Enum.GetValues<DeviceType>()
            .Where(t => MatterBridgeProjection.IsEligibleType(t, exposeCoordinators: false))
            .ToList();

        eligible.Should().BeEquivalentTo(
            Enum.GetValues<DeviceType>().Where(t => t is not (DeviceType.Coordinator or DeviceType.Unknown or DeviceType.EvCharger)));
        eligible.Should().Contain(DeviceType.Camera);
        eligible.Should().Contain(DeviceType.Light);
        eligible.Should().Contain(DeviceType.AlarmControlPanel);
    }

    [Fact]
    public void Camera_is_exposable_and_does_not_depend_on_the_coordinator_opt_in()
    {
        MatterBridgeProjection.IsEligibleType(DeviceType.Camera, exposeCoordinators: false).Should().BeTrue();
        MatterBridgeProjection.IsEligibleType(DeviceType.Camera, exposeCoordinators: true).Should().BeTrue();
    }

    [Fact]
    public void Scene_projects_to_the_marker_shaped_expose_device()
    {
        var sceneId = Guid.NewGuid();
        var device = MatterBridgeProjection.ToSceneExposeDevice(sceneId, "Movie Night");

        device.LogicalDeviceId.Should().Be(sceneId.ToString());
        device.FriendlyName.Should().Be("Movie Night");
        device.DeviceType.Should().Be(DeviceType.Unknown);
        device.AvailabilityDescriptor.Capabilities.Should().BeEmpty();

        device.UnmappedProperties.Should().NotBeNull();
        device.UnmappedProperties!.Should().ContainSingle(p => p.Key == "reeve.kind" && p.CurrentValue == "scene");
        device.UnmappedProperties!.Should().ContainSingle(p => p.Key == "reeve.sceneId" && p.CurrentValue == sceneId.ToString());
    }

    [Fact]
    public void An_exported_name_override_replaces_the_friendly_name_the_ecosystem_sees()
    {
        Expose(DeviceType.Switch, new MatterDeviceExposure("Korytarz", null, null), "Światło Korytarz").FriendlyName.Should().Be("Korytarz");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_override_leaves_the_reeve_friendly_name_alone(string? exportedName)
    {
        Expose(DeviceType.Switch, new MatterDeviceExposure(exportedName, null, null), "Światło Korytarz").FriendlyName.Should().Be("Światło Korytarz");
    }

    [Theory]
    [InlineData(DeviceType.Switch, "plug", "plug")]
    [InlineData(DeviceType.Switch, "light", "light")]
    [InlineData(DeviceType.Outlet, "light", "light")]
    [InlineData(DeviceType.Switch, "switch", "switch")]
    [InlineData(DeviceType.Outlet, "Switch", "switch")]
    [InlineData(DeviceType.Light, "switch", null)]
    [InlineData(DeviceType.Switch, null, null)]
    [InlineData(DeviceType.Switch, "dimmer", null)]
    [InlineData(DeviceType.Light, "plug", null)]
    [InlineData(DeviceType.Sensor, "light", null)]
    public void The_on_off_kind_override_reaches_the_bridge_only_for_a_switch_or_outlet(DeviceType type, string? stored, string? expected)
    {
        Expose(type, new MatterDeviceExposure(null, stored, null)).OnOffKind.Should().Be(expected);
    }

    [Theory]
    [InlineData(DeviceType.Switch, null, null, null)]
    [InlineData(DeviceType.Switch, "light", null, "light")]
    [InlineData(DeviceType.Switch, "plug", null, "plug")]
    [InlineData(DeviceType.Outlet, "light", null, "light")]
    [InlineData(DeviceType.Switch, "light", "switch", "switch")]
    [InlineData(DeviceType.Outlet, "light", "plug", "plug")]
    [InlineData(DeviceType.Switch, null, "plug", "plug")]
    [InlineData(DeviceType.Fan, "light", null, null)]
    [InlineData(DeviceType.Light, "plug", "plug", null)]
    public void The_applied_auto_kind_decides_the_matter_type_unless_the_operator_overrode_it(
        DeviceType type, string? applied, string? stored, string? expected)
    {
        Expose(type, new MatterDeviceExposure(null, stored, applied)).OnOffKind.Should().Be(expected);
    }

    [Theory]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Light, "light")]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Outlet, "plug")]
    [InlineData(DeviceType.Outlet, BasicTilePresentation.Light, "light")]
    [InlineData(DeviceType.Outlet, BasicTilePresentation.Outlet, null)]
    [InlineData(DeviceType.Fan, BasicTilePresentation.Outlet, null)]
    [InlineData(DeviceType.Fan, BasicTilePresentation.Light, null)]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Auto, null)]
    public void Shows_as_asks_for_a_kind_only_where_the_type_can_be_shown_so(DeviceType type, BasicTilePresentation showsAs, string? expected)
    {
        MatterBridgeProjection.KindFromShowsAs(type, showsAs).Should().Be(expected);
    }

    [Theory]
    [InlineData(DeviceType.Switch, null, null, null, "switch", false, null)]
    [InlineData(DeviceType.Outlet, null, null, null, "plug", false, null)]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Light, null, null, "switch", false, "light")]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Light, "light", null, "light", true, null)]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Outlet, "light", null, "light", true, "plug")]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Auto, "light", null, "light", true, "switch")]
    [InlineData(DeviceType.Switch, BasicTilePresentation.Outlet, null, "light", "switch", false, null)]
    [InlineData(DeviceType.Outlet, BasicTilePresentation.Outlet, null, null, "plug", false, null)]
    public void The_admin_screen_sees_what_auto_gives_and_what_a_resync_would_change(
        DeviceType type, BasicTilePresentation? showsAs, string? applied, string? stored, string auto, bool followsShowsAs, string? pending)
    {
        MatterBridgeProjection.DescribeOnOffKind(type, showsAs, applied, stored).Should().Be(new OnOffKindResolution(auto, followsShowsAs, pending));
    }

    [Fact]
    public void A_type_the_choice_does_not_apply_to_has_no_effective_matter_type()
    {
        MatterBridgeProjection.DescribeOnOffKind(DeviceType.Fan, BasicTilePresentation.Light, "light", "light").Should().BeNull();
    }

    [Fact]
    public void Area_labels_travel_with_their_area_tokens_and_none_means_no_field()
    {
        var exposure = new MatterDeviceExposure(null, null, null);
        var labels = new Dictionary<string, string> { ["Kuchnia"] = "Kitchen" };

        Expose(DeviceType.Vacuum, exposure with { AreaLabels = labels }).AreaLabels.Should().Equal(labels);
        Expose(DeviceType.Vacuum, exposure with { AreaLabels = new Dictionary<string, string>() }).AreaLabels.Should().BeNull();
        Expose(DeviceType.Vacuum, exposure).AreaLabels.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_silence_of_a_device_travels_with_it(bool silent)
    {
        var exposed = MatterBridgeProjection.ToExposeDevice(
            Guid.NewGuid(), "Sensor", null, DeviceType.Sensor, new MatterDeviceExposure(null, null, null),
            new MatterBridgeDeviceContent("Online", null, null, Silent: silent));

        exposed.Silent.Should().Be(silent);
    }

    [Fact]
    public void An_unmapped_property_without_a_display_name_is_shown_under_its_key()
    {
        var exposed = MatterBridgeProjection.ToExposeDevice(
            Guid.NewGuid(), "Lamp", null, DeviceType.Light, new MatterDeviceExposure(null, null, null),
            new MatterBridgeDeviceContent("Online", null, null, [new CanonicalUnmappedProperty("linkquality", UnmappedPropertyValueType.Number, "120")]));

        exposed.UnmappedProperties.Should().ContainSingle().Which.DisplayName.Should().Be("linkquality");
    }

    private static MatterBridgeExposeDevice Expose(DeviceType type, MatterDeviceExposure exposure, string friendlyName = "Device") =>
        MatterBridgeProjection.ToExposeDevice(Guid.NewGuid(), friendlyName, null, type, exposure, new MatterBridgeDeviceContent("Online", null, null));

    private static Reeve.Contracts.Devices.DeviceCommandResult MakeResponse(string status, string? failureReason) =>
        PluginFacadeRecordMapper.ToRecord(new DeviceCommandResponse(
            CommandLogId: Guid.NewGuid(),
            DeviceId: Guid.NewGuid(),
            CommandName: "light.isOn",
            Status: status,
            FailureReason: failureReason,
            CreatedAtUtc: DateTimeOffset.UnixEpoch,
            CompletedAtUtc: DateTimeOffset.UnixEpoch));
}
