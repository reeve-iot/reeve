using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization.Reconciling;

public sealed class AccessStateTests
{
    private static readonly Guid Active = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();
    private static readonly Guid OtherDevice = Guid.NewGuid();

    private static AccessRows Rows(
        (Guid Id, UserStatus Status)[]? users = null,
        (Guid UserId, string Code)[]? codes = null,
        (Guid UserId, Guid DeviceId, DeviceAccessOverrideMode Mode)[]? overrides = null,
        (Guid UserId, Guid DeviceId, DayOfWeek Day, TimeOnly Start, TimeOnly End)[]? windows = null,
        (Guid DeviceId, Guid OwnerUserId)[]? presenceDevices = null) =>
        new(users ?? [], codes ?? [], overrides ?? [], windows ?? [], presenceDevices ?? []);

    [Theory]
    [InlineData("devices.view")]
    [InlineData("devices.control")]
    public void An_active_user_with_view_or_control_through_a_role_receives_every_devices_push(string code)
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, code)]));

        state.ViewersOf(Device).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void A_user_with_neither_code_receives_no_push()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "automations.view")]));

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public void A_disabled_or_pending_user_receives_no_push_even_with_a_role(UserStatus status)
    {
        var state = AccessState.Build(Rows([(Active, status)], [(Active, "devices.view")]));

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    private static readonly Guid OthersPresence = Guid.NewGuid();

    private static AccessState WithOthersPresence(string readerCode, params (Guid UserId, Guid DeviceId, DeviceAccessOverrideMode Mode)[] overrides) =>
        AccessState.Build(
            Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)],
                [(Active, "devices.view"), (Active, readerCode), (Other, "devices.view")],
                overrides, presenceDevices: [(OthersPresence, Other)]));

    private static bool CanView(AccessState state, Guid userId, Guid deviceId, params string[] codes) =>
        DeviceAccessContextProvider.ResolveAccess(state.ContextOf(userId, codes), deviceId, DateTimeOffset.UtcNow).CanView;

    [Fact]
    public void Another_members_presence_device_is_hidden_from_a_reader_without_the_location_permissions()
    {
        var state = WithOthersPresence("devices.control");

        state.ViewersOf(OthersPresence).UserIds.Should().NotContain(Active);
        CanView(state, Active, OthersPresence, "devices.view", "devices.control").Should().BeFalse();
        state.ViewersOf(Device).UserIds.Should().Contain(Active);
        CanView(state, Active, Device, "devices.view", "devices.control").Should().BeTrue();
    }

    [Theory]
    [InlineData("locations.view")]
    [InlineData("home.manage")]
    public void Another_members_presence_device_reaches_a_reader_with_a_location_permission(string code)
    {
        var state = WithOthersPresence(code);

        state.ViewersOf(OthersPresence).UserIds.Should().Contain(Active);
        CanView(state, Active, OthersPresence, "devices.view", code).Should().BeTrue();
    }

    [Fact]
    public void A_member_always_sees_their_own_presence_device()
    {
        var state = WithOthersPresence("devices.control");

        state.ViewersOf(OthersPresence).UserIds.Should().Contain(Other);
        CanView(state, Other, OthersPresence, "devices.view").Should().BeTrue();
    }

    [Fact]
    public void A_view_only_override_still_admits_a_reader_to_another_members_presence_device()
    {
        var state = WithOthersPresence("devices.control", (Active, OthersPresence, DeviceAccessOverrideMode.ViewOnly));

        state.ViewersOf(OthersPresence).UserIds.Should().Contain(Active);
        CanView(state, Active, OthersPresence, "devices.view").Should().BeTrue();
    }

    [Fact]
    public void A_hidden_override_removes_the_user_from_that_device_only()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)], [(Active, "devices.view"), (Other, "devices.view")],
            [(Active, Device, DeviceAccessOverrideMode.Hidden)]));

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
        state.ViewersOf(Device).UserIds.Should().Contain(Other);
        state.ViewersOf(OtherDevice).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void A_view_only_override_admits_a_user_without_a_role_permission_to_that_device_only()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [],
            [(Active, Device, DeviceAccessOverrideMode.ViewOnly)]));

        state.ViewersOf(Device).UserIds.Should().Contain(Active);
        state.ViewersOf(OtherDevice).UserIds.Should().NotContain(Active);
    }

    [Fact]
    public void A_view_only_override_of_a_disabled_user_admits_nobody()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Disabled)], [],
            [(Active, Device, DeviceAccessOverrideMode.ViewOnly)]));

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    [Fact]
    public void Devices_with_equal_viewer_sets_share_one_instance_and_an_override_gets_its_own()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)],
            [(Active, "devices.view"), (Other, "devices.view")],
            [(Active, Device, DeviceAccessOverrideMode.Hidden)]));

        state.ViewersOf(OtherDevice).Should().BeSameAs(state.ViewersOf(Guid.NewGuid()));
        state.ViewersOf(Device).Should().NotBeSameAs(state.ViewersOf(OtherDevice));
    }

    [Fact]
    public void A_device_no_state_names_reaches_the_default_audience()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "devices.view")]));

        state.ViewersOf(Guid.NewGuid()).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void The_context_of_a_user_carries_their_role_codes_overrides_and_windows()
    {
        var start = new TimeOnly(8, 0);
        var end = new TimeOnly(17, 0);
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "DEVICES.VIEW")],
            [(Active, Device, DeviceAccessOverrideMode.Hidden)], [(Active, Device, DayOfWeek.Monday, start, end)]));

        state.RoleCodesOf(Active).Should().Contain("devices.view");
        var context = state.ContextOf(Active, state.RoleCodesOf(Active));
        context.BaseCanView.Should().BeTrue();
        context.BaseCanControl.Should().BeFalse();
        context.Overrides[Device].Should().Be(DeviceAccessOverrideMode.Hidden);
        context.TimeWindows[Device].Should().Contain((DayOfWeek.Monday, start, end));
    }

    [Fact]
    public void The_context_of_an_unknown_user_grants_nothing()
    {
        var state = AccessState.Build(Rows());

        var context = state.ContextOf(Guid.NewGuid(), state.RoleCodesOf(Guid.NewGuid()));
        context.BaseCanView.Should().BeFalse();
        context.BaseCanControl.Should().BeFalse();
        context.Overrides.Should().BeEmpty();
        context.TimeWindows.Should().BeEmpty();
    }

    [Fact]
    public void Token_codes_replace_the_role_codes_in_the_context()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "devices.control")]));

        var context = state.ContextOf(Active, ["devices.view"]);
        context.BaseCanView.Should().BeTrue();
        context.BaseCanControl.Should().BeFalse();
    }

    [Fact]
    public void Codes_are_matched_case_insensitively()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "DEVICES.CONTROL")]));

        state.ContextOf(Active, state.RoleCodesOf(Active)).BaseCanControl.Should().BeTrue();
    }

    [Fact]
    public void An_active_user_is_granted_their_roles_and_codes_once_each()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "rooms.view"), (Active, "devices.view"), (Active, "Devices.View")])
            with { RoleNames = [(Active, "Member"), (Active, "Guest")] });

        var grants = state.GrantsOf(Active)!;

        grants.Roles.Should().Equal("Guest", "Member");
        grants.Permissions.Should().Equal(["devices.view", "rooms.view"], StringComparer.OrdinalIgnoreCase.Equals);
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public void A_suspended_or_pending_user_is_granted_nothing(UserStatus status)
    {
        var state = AccessState.Build(Rows([(Active, status)], [(Active, "devices.view")]) with { RoleNames = [(Active, "Member")] });

        state.GrantsOf(Active).Should().BeNull();
    }

    [Fact]
    public void A_token_is_live_until_it_expires_and_never_when_the_state_does_not_hold_it()
    {
        var now = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
        var endless = Guid.NewGuid();
        var expiring = Guid.NewGuid();
        var state = AccessState.Build(Rows() with { LiveTokens = [(endless, null), (expiring, now.AddMinutes(1))] });

        state.IsTokenLive(endless, now).Should().BeTrue();
        state.IsTokenLive(expiring, now).Should().BeTrue();
        state.IsTokenLive(expiring, now.AddMinutes(1)).Should().BeFalse();
        state.IsTokenLive(Guid.NewGuid(), now).Should().BeFalse();
    }

    private static readonly HomeLocalMoment MondayNoon = new(DayOfWeek.Monday, new TimeOnly(12, 0));

    public static TheoryData<string[], bool> Readers => new()
    {
        { [], true },
        { [], false },
        { ["devices.view"], true },
        { ["devices.view"], false },
        { ["devices.control"], true },
        { ["devices.view", "home.manage"], true },
        { ["home.manage"], true },
    };

    [Theory]
    [MemberData(nameof(Readers))]
    public void The_list_of_visible_devices_holds_exactly_the_devices_a_single_check_admits(string[] codes, bool isZoneKnown)
    {
        DeviceAccessOverrideMode?[] modes = [null, DeviceAccessOverrideMode.Hidden, DeviceAccessOverrideMode.ViewOnly];
        (TimeOnly Start, TimeOnly End)?[] windows = [null, (new(8, 0), new(17, 0)), (new(18, 0), new(20, 0))];
        Guid?[] owners = [null, Active, Other];
        var devices = (from mode in modes from window in windows from owner in owners select (Id: Guid.NewGuid(), mode, window, owner)).ToArray();
        var state = AccessState.Build(Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)],
            overrides: [.. devices.Where(device => device.mode is not null).Select(device => (Active, device.Id, device.mode!.Value))],
            windows: [.. devices.Where(device => device.window is not null)
                .Select(device => (Active, device.Id, DayOfWeek.Monday, device.window!.Value.Start, device.window.Value.End))],
            presenceDevices: [.. devices.Where(device => device.owner is not null).Select(device => (device.Id, device.owner!.Value))]));
        var homeNow = new Lazy<HomeLocalMoment?>(isZoneKnown ? MondayNoon : null);

        var visible = state.VisibleDevices(Active, codes, homeNow);
        var permanentlyVisible = state.PermanentlyVisibleDevices(Active, codes);

        devices.Where(device => visible.ByDefault != visible.Exceptions.Contains(device.Id)).Should().Equal(
            devices.Where(device => state.EffectiveDeviceAccess(Active, device.Id, codes, homeNow).CanView));
        devices.Where(device => permanentlyVisible.ByDefault != permanentlyVisible.Exceptions.Contains(device.Id)).Should().Equal(
            devices.Where(device => state.PermanentDeviceAccess(Active, device.Id, codes).CanView));
        visible.ByDefault.Should().Be(state.EffectiveDeviceAccess(Active, Guid.NewGuid(), codes, homeNow).CanView);
    }

    [Fact]
    public void A_device_outside_its_time_window_is_out_of_reach_now_but_not_permanently()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)],
            windows: [(Active, Device, DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(20, 0))]));

        state.EffectiveDeviceAccess(Active, Device, ["devices.view"], new(MondayNoon)).CanView.Should().BeFalse();
        state.EffectiveDeviceAccess(Active, Device, ["devices.view"], new(MondayNoon with { Time = new TimeOnly(19, 0) })).CanView.Should().BeTrue();
        state.PermanentDeviceAccess(Active, Device, ["devices.view"]).CanView.Should().BeTrue();
    }

    [Fact]
    public void The_household_time_is_only_asked_for_when_a_time_window_applies()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)]));
        var homeNow = new Lazy<HomeLocalMoment?>(() => throw new InvalidOperationException());

        state.EffectiveDeviceAccess(Active, Device, ["devices.view"], homeNow).CanView.Should().BeTrue();
        state.VisibleDevices(Active, ["devices.view"], homeNow).ByDefault.Should().BeTrue();
        state.VisibleScenes(Active, ["scenes.control"], homeNow).ByDefault.Should().BeTrue();
    }

    [Theory]
    [InlineData("scenes.control", true)]
    [InlineData("scenes.manage", true)]
    [InlineData("devices.view", false)]
    public void Scenes_follow_the_role_the_hidden_override_and_the_time_window(string code, bool seesScenes)
    {
        Guid hidden = Guid.NewGuid(), closed = Guid.NewGuid(), open = Guid.NewGuid(), plain = Guid.NewGuid();
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)]) with
        {
            SceneOverrides = [(Active, hidden, SceneAccessOverrideMode.Hidden)],
            SceneWindows =
            [
                (Active, closed, DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(20, 0)),
                (Active, open, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(17, 0)),
            ],
        });
        var homeNow = new Lazy<HomeLocalMoment?>(MondayNoon);
        bool CanAccess(Guid sceneId) => state.EffectiveSceneAccess(Active, sceneId, [code], homeNow).CanAccess;

        CanAccess(hidden).Should().BeFalse();
        CanAccess(closed).Should().BeFalse();
        CanAccess(open).Should().Be(seesScenes);
        CanAccess(plain).Should().Be(seesScenes);
        var visible = state.VisibleScenes(Active, [code], homeNow);
        Guid[] scenes = [hidden, closed, open, plain];
        scenes.Where(id => visible.ByDefault != visible.Exceptions.Contains(id)).Should().Equal(scenes.Where(CanAccess));
    }
}
