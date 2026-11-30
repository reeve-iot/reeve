using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Tests;

public sealed class TimeWindowAuthorizationTests
{
    private static readonly IReadOnlyCollection<string> ViewAndControl =
        [PermissionCodes.DevicesView, PermissionCodes.DevicesControl];

    private static readonly IReadOnlyCollection<string> ViewOnly =
        [PermissionCodes.DevicesView];

    private static readonly IReadOnlyCollection<string> NoPermissions = [];

    [Fact]
    public void IsWithinAllowedWindow_returns_true_when_no_windows_configured()
    {
        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow([], DateTimeOffset.UtcNow, "Etc/UTC");

        result.Should().BeTrue();
    }

    [Fact]
    public void IsWithinAllowedWindow_returns_true_when_current_time_is_inside_window()
    {
        var monday0900 = new DateTimeOffset(2024, 1, 8, 9, 0, 0, TimeSpan.Zero);
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)) };

        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, monday0900, "Etc/UTC");

        result.Should().BeTrue();
    }

    [Fact]
    public void IsWithinAllowedWindow_returns_false_when_current_time_is_before_window()
    {
        var monday0700 = new DateTimeOffset(2024, 1, 8, 7, 0, 0, TimeSpan.Zero);
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)) };

        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, monday0700, "Etc/UTC");

        result.Should().BeFalse();
    }

    [Fact]
    public void IsWithinAllowedWindow_returns_false_when_current_time_equals_end_time()
    {
        var monday1800 = new DateTimeOffset(2024, 1, 8, 18, 0, 0, TimeSpan.Zero);
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)) };

        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, monday1800, "Etc/UTC");

        result.Should().BeFalse();
    }

    [Fact]
    public void IsWithinAllowedWindow_returns_false_when_wrong_day_of_week()
    {
        var tuesday0900 = new DateTimeOffset(2024, 1, 9, 9, 0, 0, TimeSpan.Zero);
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)) };

        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, tuesday0900, "Etc/UTC");

        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-10-31T00:46:00Z", null)]
    [InlineData("2026-10-31T00:46:00Z", "Europe/Warsaw")]
    [InlineData("2026-10-30T22:30:00Z", "Europe/Warsaw")]
    [InlineData("2026-04-28T10:00:00Z", "Etc/UTC")]
    public void IsWithinAllowedWindow_is_false_for_an_all_day_window_three_days_from_the_evaluated_instant(string instant, string? zone)
    {
        var now = DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);
        var threeDaysOn = (DayOfWeek)(((int)now.DayOfWeek + 3) % 7);
        var windows = new[] { (threeDaysOn, new TimeOnly(0, 0), new TimeOnly(23, 59)) };

        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, now, zone).Should().BeFalse();
    }

    [Fact]
    public void IsWithinAllowedWindow_returns_true_when_any_window_matches()
    {
        var saturday1200 = new DateTimeOffset(2024, 1, 13, 12, 0, 0, TimeSpan.Zero);
        var windows = new[]
        {
            (DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)),
            (DayOfWeek.Saturday, new TimeOnly(10, 0), new TimeOnly(14, 0)),
        };

        var result = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, saturday1200, "Etc/UTC");

        result.Should().BeTrue();
    }

    [Fact]
    public void ResolveDeviceAccess_hides_device_when_outside_time_window()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            ViewAndControl,
            overrideMode: null,
            isWithinAllowedWindow: false,
            isTimeRestricted: true);

        result.CanView.Should().BeFalse();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.TimeWindowRestriction);
        result.IsTimeRestricted.Should().BeTrue();
        result.IsWithinAllowedWindow.Should().BeFalse();
    }

    [Fact]
    public void ResolveDeviceAccess_applies_override_mode_when_inside_window()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            ViewAndControl,
            overrideMode: DeviceAccessOverrideMode.ViewOnly,
            isWithinAllowedWindow: true,
            isTimeRestricted: true);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.ViewOnlyOverride);
        result.IsTimeRestricted.Should().BeTrue();
        result.IsWithinAllowedWindow.Should().BeTrue();
    }

    [Fact]
    public void ResolveDeviceAccess_allows_full_access_when_inside_window_and_no_override()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            ViewAndControl,
            overrideMode: null,
            isWithinAllowedWindow: true,
            isTimeRestricted: true);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeTrue();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.RolePermissions);
    }

    [Fact]
    public void ResolveDeviceAccess_hides_device_when_hidden_override_inside_window()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            ViewAndControl,
            overrideMode: DeviceAccessOverrideMode.Hidden,
            isWithinAllowedWindow: true,
            isTimeRestricted: true);

        result.CanView.Should().BeFalse();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.HiddenOverride);
    }

    [Fact]
    public void ResolveDeviceAccess_no_windows_uses_role_permissions()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            ViewOnly,
            overrideMode: null,
            isWithinAllowedWindow: true,
            isTimeRestricted: false);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.RolePermissions);
        result.IsTimeRestricted.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, null, null, true)]
    [InlineData(true, null, null, false)]
    [InlineData(true, PermissionCodes.LocationsView, null, true)]
    [InlineData(true, PermissionCodes.HomeManage, null, true)]
    [InlineData(true, null, DeviceAccessOverrideMode.ViewOnly, true)]
    public void Another_members_presence_device_is_seen_only_with_a_location_permission_or_an_override(
        bool isAnotherMembersPresenceDevice, string? extraCode, DeviceAccessOverrideMode? overrideMode, bool expectedView)
    {
        IReadOnlyCollection<string> codes = extraCode is null ? ViewAndControl : [.. ViewAndControl, extraCode];

        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            codes, overrideMode, isAnotherMembersPresenceDevice: isAnotherMembersPresenceDevice);

        result.CanView.Should().Be(expectedView);
        if (!expectedView)
        {
            result.CanControl.Should().BeFalse();
        }
    }

    [Fact]
    public void Window_evaluated_in_home_local_time()
    {
        var utcNow = new DateTimeOffset(2024, 1, 9, 2, 0, 0, TimeSpan.Zero);
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(20, 0), new TimeOnly(22, 0)) };

        var utcResult = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, utcNow, "America/New_York");
        utcResult.Should().BeTrue("21:00 Monday in America/New_York is inside the Monday 20:00-22:00 window");

        var fallbackResult = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, utcNow, "Etc/UTC");
        fallbackResult.Should().BeFalse("02:00 Tuesday in UTC is outside the Monday window");
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, "2024-01-08T22:00:00Z", true)]
    [InlineData(DayOfWeek.Monday, "2024-01-08T23:59:00Z", true)]
    [InlineData(DayOfWeek.Monday, "2024-01-09T00:00:00Z", true)]
    [InlineData(DayOfWeek.Monday, "2024-01-09T05:59:00Z", true)]
    [InlineData(DayOfWeek.Monday, "2024-01-09T06:00:00Z", false)]
    [InlineData(DayOfWeek.Monday, "2024-01-08T05:00:00Z", false)]
    [InlineData(DayOfWeek.Monday, "2024-01-08T00:00:00Z", false)]
    [InlineData(DayOfWeek.Monday, "2024-01-08T12:00:00Z", false)]
    [InlineData(DayOfWeek.Monday, "2024-01-09T22:30:00Z", false)]
    [InlineData(DayOfWeek.Saturday, "2024-01-14T05:00:00Z", true)]
    [InlineData(DayOfWeek.Saturday, "2024-01-13T05:00:00Z", false)]
    [InlineData(DayOfWeek.Sunday, "2024-01-08T05:00:00Z", true)]
    [InlineData(DayOfWeek.Sunday, "2024-01-07T05:00:00Z", false)]
    public void A_window_crossing_midnight_grants_its_after_midnight_part_on_the_next_day(DayOfWeek day, string instant, bool expected)
    {
        var windows = new[] { (day, new TimeOnly(22, 0), new TimeOnly(6, 0)) };

        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, Instant(instant), "Etc/UTC").Should().Be(expected);
    }

    [Theory]
    [InlineData("2024-01-08T23:59:59Z", true)]
    [InlineData("2024-01-09T00:00:00Z", false)]
    [InlineData("2024-01-08T00:00:00Z", false)]
    public void A_window_ending_at_midnight_grants_nothing_on_the_next_day(string instant, bool expected)
    {
        var windows = new[] { (DayOfWeek.Monday, new TimeOnly(22, 0), new TimeOnly(0, 0)) };

        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, Instant(instant), "Etc/UTC").Should().Be(expected);
    }

    [Fact]
    public void A_moment_copied_onto_another_day_takes_that_days_previous_day()
    {
        var saturdayEvening = new HomeLocalMoment(DayOfWeek.Saturday, new TimeOnly(23, 0));

        var mondayMorning = saturdayEvening with { Day = DayOfWeek.Monday, Time = new TimeOnly(5, 0) };

        AccessTimeWindows.IsOpen(DayOfWeek.Sunday, new TimeOnly(22, 0), new TimeOnly(6, 0), mondayMorning).Should().BeTrue();
        AccessTimeWindows.IsOpen(DayOfWeek.Friday, new TimeOnly(22, 0), new TimeOnly(6, 0), mondayMorning).Should().BeFalse();
    }

    [Theory]
    [InlineData("Not/AReal_Zone")]
    [InlineData(null)]
    [InlineData("   ")]
    public void An_unresolvable_home_time_zone_is_outside_every_window(string? zone)
    {
        var monday0900 = Instant("2024-01-08T09:00:00Z");
        var everyDay = Enum.GetValues<DayOfWeek>()
            .SelectMany(day => new[] { (day, new TimeOnly(0, 0), new TimeOnly(23, 59)), (day, new TimeOnly(22, 0), new TimeOnly(10, 0)) })
            .ToArray();

        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(everyDay, monday0900, "Etc/UTC").Should().BeTrue();
        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(everyDay, monday0900, zone).Should().BeFalse();
        AuthorizationPolicyEvaluator.IsWithinAllowedWindow([], monday0900, zone).Should().BeTrue();
    }

    private static DateTimeOffset Instant(string value) =>
        DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void DeviceAccessTimeWindow_allows_crossing_midnight_window()
    {
        var userId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var id = Guid.NewGuid();

        var act = () => new DeviceAccessTimeWindow(
            id, userId, deviceId, DayOfWeek.Monday,
            new TimeOnly(22, 0), new TimeOnly(6, 0));

        var window = act.Should().NotThrow(
            "StartTime > EndTime is a crossing-midnight window, not invalid input").Subject;
        window.StartTime.Should().Be(new TimeOnly(22, 0));
        window.EndTime.Should().Be(new TimeOnly(6, 0));
    }

    [Fact]
    public void DeviceAccessTimeWindow_constructor_throws_when_start_equals_end()
    {
        var userId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var act = () => new DeviceAccessTimeWindow(
            Guid.NewGuid(), userId, deviceId, DayOfWeek.Monday,
            new TimeOnly(9, 0), new TimeOnly(9, 0));

        act.Should().Throw<ArgumentException>().WithParameterName("startTime");
    }

    [Fact]
    public void DeviceAccessTimeWindow_constructor_succeeds_with_valid_arguments()
    {
        var userId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var id = Guid.NewGuid();

        var window = new DeviceAccessTimeWindow(
            id, userId, deviceId, DayOfWeek.Friday,
            new TimeOnly(8, 0), new TimeOnly(18, 0));

        window.Id.Should().Be(id);
        window.DayOfWeek.Should().Be(DayOfWeek.Friday);
        window.StartTime.Should().Be(new TimeOnly(8, 0));
        window.EndTime.Should().Be(new TimeOnly(18, 0));
    }
}
