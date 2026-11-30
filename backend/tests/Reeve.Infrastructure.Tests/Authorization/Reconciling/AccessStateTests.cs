using AwesomeAssertions;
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
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, code)]), 1);

        state.ViewersOf(Device).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void A_user_with_neither_code_receives_no_push()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "automations.view")]), 1);

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public void A_disabled_or_pending_user_receives_no_push_even_with_a_role(UserStatus status)
    {
        var state = AccessState.Build(Rows([(Active, status)], [(Active, "devices.view")]), 1);

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    private static readonly Guid OthersPresence = Guid.NewGuid();

    private static AccessState WithOthersPresence(string readerCode, params (Guid UserId, Guid DeviceId, DeviceAccessOverrideMode Mode)[] overrides) =>
        AccessState.Build(
            Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)],
                [(Active, "devices.view"), (Active, readerCode), (Other, "devices.view")],
                overrides, presenceDevices: [(OthersPresence, Other)]),
            1);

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
            [(Active, Device, DeviceAccessOverrideMode.Hidden)]), 1);

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
        state.ViewersOf(Device).UserIds.Should().Contain(Other);
        state.ViewersOf(OtherDevice).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void A_view_only_override_admits_a_user_without_a_role_permission_to_that_device_only()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [],
            [(Active, Device, DeviceAccessOverrideMode.ViewOnly)]), 1);

        state.ViewersOf(Device).UserIds.Should().Contain(Active);
        state.ViewersOf(OtherDevice).UserIds.Should().NotContain(Active);
    }

    [Fact]
    public void A_view_only_override_of_a_disabled_user_admits_nobody()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Disabled)], [],
            [(Active, Device, DeviceAccessOverrideMode.ViewOnly)]), 1);

        state.ViewersOf(Device).UserIds.Should().NotContain(Active);
    }

    [Fact]
    public void Devices_with_equal_viewer_sets_share_one_instance_and_an_override_gets_its_own()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active), (Other, UserStatus.Active)],
            [(Active, "devices.view"), (Other, "devices.view")],
            [(Active, Device, DeviceAccessOverrideMode.Hidden)]), 1);

        state.ViewersOf(OtherDevice).Should().BeSameAs(state.ViewersOf(Guid.NewGuid()));
        state.ViewersOf(Device).Should().NotBeSameAs(state.ViewersOf(OtherDevice));
    }

    [Fact]
    public void A_device_no_state_names_reaches_the_default_audience()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "devices.view")]), 1);

        state.ViewersOf(Guid.NewGuid()).UserIds.Should().Contain(Active);
    }

    [Fact]
    public void The_context_of_a_user_carries_their_role_codes_overrides_and_windows()
    {
        var start = new TimeOnly(8, 0);
        var end = new TimeOnly(17, 0);
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "DEVICES.VIEW")],
            [(Active, Device, DeviceAccessOverrideMode.Hidden)], [(Active, Device, DayOfWeek.Monday, start, end)]), 42);

        state.Version.Should().Be(42);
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
        var state = AccessState.Build(Rows(), 1);

        var context = state.ContextOf(Guid.NewGuid(), state.RoleCodesOf(Guid.NewGuid()));
        context.BaseCanView.Should().BeFalse();
        context.BaseCanControl.Should().BeFalse();
        context.Overrides.Should().BeEmpty();
        context.TimeWindows.Should().BeEmpty();
    }

    [Fact]
    public void Token_codes_replace_the_role_codes_in_the_context()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "devices.control")]), 1);

        var context = state.ContextOf(Active, ["devices.view"]);
        context.BaseCanView.Should().BeTrue();
        context.BaseCanControl.Should().BeFalse();
    }

    [Fact]
    public void Codes_are_matched_case_insensitively()
    {
        var state = AccessState.Build(Rows([(Active, UserStatus.Active)], [(Active, "DEVICES.CONTROL")]), 1);

        state.ContextOf(Active, state.RoleCodesOf(Active)).BaseCanControl.Should().BeTrue();
    }
}
