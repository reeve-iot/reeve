using AwesomeAssertions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorNotificationIdsTests
{
    private static readonly int[] Slots = [1, 2, 3, 4];

    [Fact]
    public void Alarm_notices_and_the_problem_notification_never_share_an_id()
    {
        var alarms = Slots.Select(BabyMonitorNotificationIds.Alarm).ToList();
        var notices = Enumerable.Range(0, 500).Select(BabyMonitorNotificationIds.Notice).Distinct().ToList();

        alarms.Should().OnlyHaveUniqueItems();
        alarms.Should().NotIntersectWith(notices);
        notices.Should().NotContain(BabyMonitorNotificationIds.Problem);
        alarms.Should().NotContain(BabyMonitorNotificationIds.Problem);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(49)]
    [InlineData(50)]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void A_notice_id_always_stays_inside_the_range_the_phone_sweeps_when_it_withdraws_everything(int counter)
    {
        BabyMonitorNotificationIds.IsBabyMonitor(BabyMonitorNotificationIds.Notice(counter)).Should().BeTrue();
    }

    [Fact]
    public void Every_baby_monitor_notification_is_recognised_and_an_unrelated_one_is_not()
    {
        Slots.Select(BabyMonitorNotificationIds.Alarm).Append(BabyMonitorNotificationIds.Problem)
            .Should().NotBeEmpty().And.OnlyContain(id => BabyMonitorNotificationIds.IsBabyMonitor(id));
        BabyMonitorNotificationIds.IsBabyMonitor(4201).Should().BeFalse("the background service's tile is not ours to cancel");
        BabyMonitorNotificationIds.IsBabyMonitor(5000).Should().BeFalse("automation notifications are not ours to cancel");
    }

    [Fact]
    public void Only_a_profiles_alarm_notification_is_recognised_as_an_alarm()
    {
        Slots.Select(BabyMonitorNotificationIds.Alarm).Should().NotBeEmpty().And.OnlyContain(id => BabyMonitorNotificationIds.IsAlarm(id));
        Enumerable.Range(0, 100).Select(BabyMonitorNotificationIds.Notice).Should().NotBeEmpty().And.OnlyContain(id => !BabyMonitorNotificationIds.IsAlarm(id));
        BabyMonitorNotificationIds.IsAlarm(BabyMonitorNotificationIds.Problem).Should().BeFalse();
    }

    [Fact]
    public void No_two_buttons_of_any_slot_share_a_request_code()
    {
        var codes = Slots.SelectMany(slot => Enum.GetValues<BabyMonitorNotificationAction>()
            .Select(action => BabyMonitorNotificationIds.ActionRequestCode(slot, action))).ToList();

        codes.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Each_alert_channel_version_is_its_own_channel_and_an_unset_version_is_the_first()
    {
        BabyMonitorNotificationIds.AlertChannelId(2).Should().NotBe(BabyMonitorNotificationIds.AlertChannelId(1));
        BabyMonitorNotificationIds.AlertChannelId(0).Should().Be(BabyMonitorNotificationIds.AlertChannelId(1));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public void A_channel_is_replaced_only_when_it_was_born_before_the_grant_and_still_cannot_bypass(
        bool granted, bool createdWithAccess, bool bypasses, bool expected)
    {
        BabyMonitorNotificationIds.AlertChannelNeedsReversion(granted, createdWithAccess, bypasses).Should().Be(expected);
    }
}
