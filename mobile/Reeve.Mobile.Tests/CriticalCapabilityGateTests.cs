using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class CriticalCapabilityGateTests
{
    private static DeviceDetailViewModel BuildSut(FakeReeveApiClient apiClient, MutableTimeProvider clock) =>
        new(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient), timeProvider: clock);

    private static FakeReeveApiClient ApiWith(CapabilityAvailabilityDescriptor descriptor, List<DeviceCommand> commands) =>
        new()
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };

    [Fact]
    public async Task Critical_enum_chip_selection_arms_confirm_and_does_not_dispatch_on_the_first_tap()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("alarm.systemMode", CapabilityKind.Enum, Controllable: true, "System mode",
                AllowedTokens: ["arm", "disarm"], IsCritical: true),
        ]);
        var sut = BuildSut(ApiWith(descriptor, commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        var enumRow = sut.ControlRows.OfType<EnumControlRow>().Single();
        var disarm = enumRow.Options.Single(option => option.Token == "disarm");

        enumRow.SelectedOption = disarm;

        sut.ShowConfirm.Should().BeTrue("a critical enum arms Confirm? on the first tap");
        sut.PendingConfirmKey.Should().Be("alarm.systemMode");
        commands.Should().BeEmpty("a critical enum must not dispatch on the first chip tap");

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.PressCapabilityAsync("alarm.systemMode", DeviceCommandValue.Enum("alarm.systemMode", "disarm"));

        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("alarm.systemMode");
        value.Kind.Should().Be(CapabilityKind.Enum);
        value.TokenValue.Should().Be("disarm");
    }

    [Fact]
    public async Task Critical_vessel_step_arms_confirm_and_dispatches_only_on_the_confirming_second_step()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Cover,
        [
            new CapabilityAvailability("cover.position", CapabilityKind.Number, Controllable: true, "Position",
                Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        var sut = BuildSut(ApiWith(descriptor, commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(0.7, "70 %"));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("cover.position");
        commands.Should().BeEmpty("a critical number level change must not dispatch on the first step tap");

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(0.7, "70 %"));

        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("cover.position");
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(70);
    }

    [Fact]
    public async Task A_non_critical_enum_chip_still_dispatches_immediately()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.effect", CapabilityKind.Enum, Controllable: true, "Effect",
                AllowedTokens: ["none", "rainbow"]),
        ]);
        var sut = BuildSut(ApiWith(descriptor, commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        var enumRow = sut.ControlRows.OfType<EnumControlRow>().Single();
        enumRow.SelectedOption = enumRow.Options.Single(option => option.Token == "rainbow");

        sut.ShowConfirm.Should().BeFalse("a non-critical enum never arms — it dispatches on the first tap");
        commands.Should().ContainSingle().Which.Values.Should().ContainSingle().Which.TokenValue.Should().Be("rainbow");
    }

    private static CapabilityAvailabilityDescriptor PtzCamera(bool panCritical = false, bool tiltCritical = false)
        => new(DeviceType.Camera,
        [
            new CapabilityAvailability("camera.pan", CapabilityKind.Number, Controllable: true, "Pan",
                Unit: "degrees", Min: -170, Max: 170, IsCritical: panCritical),
            new CapabilityAvailability("camera.tilt", CapabilityKind.Number, Controllable: true, "Tilt",
                Unit: "degrees", Min: -15, Max: 24, IsCritical: tiltCritical),
        ]);

    private static readonly Dictionary<string, CanonicalCapabilityStateValue?> AimedAtZero = new(StringComparer.OrdinalIgnoreCase)
    {
        ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 0),
        ["camera.tilt"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 0),
    };

    private static FakeReeveApiClient CameraApi(CapabilityAvailabilityDescriptor descriptor, List<DeviceCommand> commands) =>
        new()
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with
            {
                DeviceType = nameof(DeviceType.Camera),
                AvailabilityDescriptor = descriptor,
                CanonicalState = AimedAtZero,
            }),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };

    private static void AimBothAxes(CameraPtzPadRow pad, MutableTimeProvider clock)
    {
        pad.PanRightCommand.Execute(null);
        pad.TiltUpCommand.Execute(null);
        clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));
    }

    private static readonly IReadOnlyList<DeviceCommandValue> AimAtFive =
        [DeviceCommandValue.Number("camera.pan", 5), DeviceCommandValue.Number("camera.tilt", 5)];

    [Fact]
    public async Task A_batched_aim_whose_SECOND_axis_is_critical_still_arms_confirm()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(tiltCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);

        sut.ShowConfirm.Should().BeTrue("any critical member arms the whole batch");
        sut.PendingConfirmKey.Should().Be(CameraPtzPadRow.PadKey);
        commands.Should().BeEmpty("a critical aim must not move the camera on the first press");
    }

    [Fact]
    public async Task Confirming_a_batched_aim_dispatches_BOTH_axes_in_one_command()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(panCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);
        commands.Should().BeEmpty();

        await sut.ConfirmPendingAsync();

        sut.ShowConfirm.Should().BeFalse();
        var command = commands.Should().ContainSingle().Subject;
        command.Values.Select(value => value.Key).Should().BeEquivalentTo(["camera.pan", "camera.tilt"]);
    }

    [Fact]
    public async Task A_non_critical_aim_dispatches_immediately_as_a_single_command()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        var pad = sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>().Single();
        AimBothAxes(pad, clock);

        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle().Which.Values.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_armed_aim_that_lapses_is_not_dispatched_by_a_later_confirm()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(panCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);
        sut.ShowConfirm.Should().BeTrue();

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        await sut.ConfirmPendingAsync();

        commands.Should().BeEmpty();
    }

    [Fact]
    public async Task The_confirm_banner_names_the_pad_rather_than_its_internal_key()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(panCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);

        sut.PendingConfirmText.Should().NotBeEmpty();
        sut.PendingConfirmText.Should().NotContain(CameraPtzPadRow.PadKey);
    }

    [Fact]
    public async Task The_pad_does_not_drive_a_critical_axis_and_arms_nothing()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(panCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        var pad = sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>().Single();
        pad.CanPan.Should().BeFalse();
        pad.CanTilt.Should().BeTrue("only the axis marked critical is withheld");
        AimBothAxes(pad, clock);
        pad.CentreCommand.Execute(null);
        pad.CommitPanDragCommand.Execute(null);
        clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));

        sut.ShowConfirm.Should().BeFalse("the pad has no discrete path, so it never arms");
        commands.Should().ContainSingle("the tilt press went out alone; nothing carried the critical pan")
            .Which.Values.Should().ContainSingle().Which.Key.Should().Be("camera.tilt");
    }

    [Fact]
    public async Task The_pad_of_a_camera_with_no_critical_axis_still_aims_at_once()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());

        var pad = sut.CameraGroups.SelectMany(group => group.Rows).OfType<CameraPtzPadRow>().Single();
        pad.CanPan.Should().BeTrue();
        pad.CanTilt.Should().BeTrue();
    }

    [Fact]
    public async Task A_batched_aim_arms_on_its_values_so_a_different_aim_re_arms_and_the_same_one_sends()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var sut = BuildSut(CameraApi(PtzCamera(panCritical: true), commands), clock);
        await sut.LoadAsync(Guid.NewGuid());
        IReadOnlyList<DeviceCommandValue> other = [DeviceCommandValue.Number("camera.pan", 9), DeviceCommandValue.Number("camera.tilt", 5)];

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);
        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, other);
        commands.Should().BeEmpty("a different aim re-arms; it does not confirm the first");

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, other);

        commands.Should().ContainSingle().Which.Values.Select(value => value.NumberValue).Should().Equal(9, 5);
    }

    [Fact]
    public async Task A_view_only_account_cannot_arm_or_send_a_batched_aim()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var api = CameraApi(PtzCamera(panCritical: true), commands);
        api.DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: false) with
        {
            DeviceType = nameof(DeviceType.Camera),
            AvailabilityDescriptor = PtzCamera(panCritical: true),
            CanonicalState = AimedAtZero,
        });
        var sut = BuildSut(api, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, AimAtFive);
        await sut.ConfirmPendingAsync();

        sut.ShowConfirm.Should().BeFalse();
        commands.Should().BeEmpty();
    }
}
