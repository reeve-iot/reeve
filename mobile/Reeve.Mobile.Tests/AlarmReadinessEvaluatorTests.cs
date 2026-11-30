using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class AlarmReadinessEvaluatorTests
{
    private static readonly AlarmReadinessFacts AllGood = new(true, true, true, true, true, 5, 7, DndFilter.Off, null, true);

    private static ReadinessItem Item(
        AlarmReadinessFacts facts,
        string id,
        IReadOnlyList<BabyMonitorMyProfileResponse>? profiles = null,
        BabyMonitorPhoneSettings? settings = null)
        => AlarmReadinessEvaluator.Evaluate(facts, profiles ?? [], settings ?? BabyMonitorPhoneSettings.Default).Single(item => item.Id == id);

    private static IReadOnlyList<ReadinessItem> Evaluate(AlarmReadinessFacts facts, IReadOnlyList<BabyMonitorMyProfileResponse> profiles)
        => AlarmReadinessEvaluator.Evaluate(facts, profiles, BabyMonitorPhoneSettings.Default);

    private static BabyMonitorMyProfileResponse Profile(bool timeLimited = false)
        => new(Guid.NewGuid(), "Jamie", Guid.NewGuid(), "Nursery", true, timeLimited);

    [Fact]
    public void A_phone_that_is_ready_has_no_red_or_amber_item_and_a_green_summary()
    {
        var items = Evaluate(AllGood, [Profile()]);

        items.Where(item => item.Light is ReadinessLight.Red or ReadinessLight.Amber).Should().BeEmpty();
        AlarmReadinessEvaluator.Summary(items).Should().Be(ReadinessLight.Green);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Notifications_are_red_when_they_or_the_alert_channel_are_off(bool allowed, bool channel)
    {
        var item = Item(AllGood with { NotificationsAllowed = allowed, AlertChannelEnabled = channel }, AlarmReadinessEvaluator.NotificationsId);

        item.Light.Should().Be(ReadinessLight.Red);
        item.Fix.Should().Be(allowed ? ReadinessFix.AlertChannel : ReadinessFix.Notifications);
    }

    [Fact]
    public void A_blocked_alarm_channel_says_the_category_is_turned_off()
    {
        var item = Item(AllGood with { AlertChannelEnabled = false, AlertChannelBlocked = true }, AlarmReadinessEvaluator.NotificationsId);

        item.Light.Should().Be(ReadinessLight.Red);
        item.Detail.Should().Contain("turned off");
        item.Fix.Should().Be(ReadinessFix.AlertChannel);
    }

    [Fact]
    public void A_lowered_alarm_channel_is_red_but_does_not_claim_it_is_turned_off()
    {
        var item = Item(AllGood with { AlertChannelEnabled = false, AlertChannelBlocked = false }, AlarmReadinessEvaluator.NotificationsId);

        item.Light.Should().Be(ReadinessLight.Red);
        item.Detail.Should().NotContain("turned off").And.Contain("full-screen");
        item.Fix.Should().Be(ReadinessFix.AlertChannel);
    }

    [Theory]
    [InlineData(AlarmReadinessEvaluator.FullScreenId, ReadinessFix.FullScreenIntent)]
    [InlineData(AlarmReadinessEvaluator.ExactAlarmsId, ReadinessFix.ExactAlarms)]
    public void A_refused_capability_is_red_with_a_fix_and_a_null_one_is_green(string id, ReadinessFix fix)
    {
        var refused = id == AlarmReadinessEvaluator.FullScreenId
            ? AllGood with { FullScreenIntentAllowed = false }
            : AllGood with { ExactAlarmsAllowed = false };
        var unknown = id == AlarmReadinessEvaluator.FullScreenId
            ? AllGood with { FullScreenIntentAllowed = null }
            : AllGood with { ExactAlarmsAllowed = null };

        Item(refused, id).Should().Match<ReadinessItem>(item => item.Light == ReadinessLight.Red && item.Fix == fix);
        Item(unknown, id).Light.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void Battery_optimisation_is_red_until_the_app_is_exempt()
    {
        Item(AllGood with { IgnoringBatteryOptimizations = false }, AlarmReadinessEvaluator.BatteryId)
            .Should().Match<ReadinessItem>(item => item.Light == ReadinessLight.Red && item.Fix == ReadinessFix.BatteryOptimization);
        Item(AllGood, AlarmReadinessEvaluator.BatteryId).Light.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void A_zero_alarm_volume_is_red_with_a_fix()
    {
        Item(AllGood with { AlarmVolume = 0 }, AlarmReadinessEvaluator.VolumeId)
            .Should().Match<ReadinessItem>(item => item.Light == ReadinessLight.Red && item.Fix == ReadinessFix.AlarmVolume);
    }

    [Fact]
    public void A_stream_below_the_phones_level_is_amber_with_a_fix_and_names_the_percentage_reached()
    {
        var item = Item(AllGood with { AlarmVolume = 2, AlarmVolumeMax = 8 }, AlarmReadinessEvaluator.VolumeId, settings: Level(60));

        item.Should().Match<ReadinessItem>(found => found.Light == ReadinessLight.Amber && found.Fix == ReadinessFix.AlarmVolume);
        item.Detail.Should().Contain("25 %").And.Contain("60 %");
    }

    [Fact]
    public void A_stream_at_the_phones_level_is_green_without_a_fix()
    {
        var item = Item(AllGood with { AlarmVolume = 2, AlarmVolumeMax = 8 }, AlarmReadinessEvaluator.VolumeId, settings: Level(25));

        item.Should().Match<ReadinessItem>(found => found.Light == ReadinessLight.Green && found.Fix == null);
    }

    [Fact]
    public void A_level_below_the_lowest_step_is_green_and_states_the_level()
    {
        var item = Item(AllGood with { AlarmVolume = 7, AlarmVolumeMax = 7 }, AlarmReadinessEvaluator.VolumeId, settings: Level(5));

        item.Light.Should().Be(ReadinessLight.Green);
        item.Detail.Should().Contain("plays at 5 %");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public void A_level_of_zero_is_amber_with_no_fix_and_says_the_ring_only_vibrates_whatever_the_stream(int stream)
    {
        var item = Item(AllGood with { AlarmVolume = stream, AlarmVolumeMax = 7 }, AlarmReadinessEvaluator.VolumeId, settings: Level(0));

        item.Should().Match<ReadinessItem>(found => found.Light == ReadinessLight.Amber && found.Fix == null);
        item.Detail.Should().Contain("no sound").And.Contain("vibrates");
    }

    [Fact]
    public void A_level_of_zero_turns_the_summary_amber_and_vibration_only_still_wins_over_it()
    {
        var muted = BabyMonitorPhoneSettings.Default with { VolumePercent = 0 };
        AlarmReadinessEvaluator.Summary(AlarmReadinessEvaluator.Evaluate(AllGood, [], muted)).Should().Be(ReadinessLight.Amber);

        var items = AlarmReadinessEvaluator.Evaluate(AllGood, [], muted with { Style = AlarmStyle.VibrationOnly });

        items.Single(item => item.Id == AlarmReadinessEvaluator.VolumeId).Light.Should().Be(ReadinessLight.Info);
    }

    [Fact]
    public void The_same_stream_is_green_at_one_level_and_amber_at_a_higher_one()
    {
        var facts = AllGood with { AlarmVolume = 3, AlarmVolumeMax = 7 };

        Item(facts, AlarmReadinessEvaluator.VolumeId, settings: Level(30)).Light.Should().Be(ReadinessLight.Green);
        Item(facts, AlarmReadinessEvaluator.VolumeId, settings: Level(80)).Light.Should().Be(ReadinessLight.Amber);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public void Vibration_only_makes_the_volume_informational_with_no_fix_and_the_summary_ignores_it(int stream)
    {
        var settings = BabyMonitorPhoneSettings.Default with { Style = AlarmStyle.VibrationOnly };
        var items = AlarmReadinessEvaluator.Evaluate(AllGood with { AlarmVolume = stream }, [], settings);

        items.Single(item => item.Id == AlarmReadinessEvaluator.VolumeId)
            .Should().Match<ReadinessItem>(item => item.Light == ReadinessLight.Info && item.Fix == null);
        AlarmReadinessEvaluator.Summary(items).Should().Be(ReadinessLight.Green);
    }

    private static BabyMonitorPhoneSettings Level(int percent) => BabyMonitorPhoneSettings.Default with { VolumePercent = percent };

    [Theory]
    [InlineData(DndFilter.TotalSilence, null, ReadinessLight.Red)]
    [InlineData(DndFilter.Priority, false, ReadinessLight.Red)]
    [InlineData(DndFilter.Priority, null, ReadinessLight.Amber)]
    [InlineData(DndFilter.Unknown, null, ReadinessLight.Amber)]
    [InlineData(DndFilter.Priority, true, ReadinessLight.Green)]
    [InlineData(DndFilter.AlarmsOnly, null, ReadinessLight.Green)]
    [InlineData(DndFilter.Off, null, ReadinessLight.Green)]
    public void Do_not_disturb_is_judged_by_whether_it_lets_alarms_through(DndFilter filter, bool? allowsAlarms, ReadinessLight expected)
    {
        var item = Item(AllGood with { Dnd = filter, PriorityModeAllowsAlarms = allowsAlarms }, AlarmReadinessEvaluator.DoNotDisturbId);

        item.Light.Should().Be(expected);
        (item.Fix is not null).Should().Be(expected != ReadinessLight.Green);
    }

    [Fact]
    public void Missing_policy_access_is_amber_and_never_red()
    {
        var items = Evaluate(AllGood with { NotificationPolicyAccess = false }, []);

        items.Single(item => item.Id == AlarmReadinessEvaluator.PolicyAccessId).Light.Should().Be(ReadinessLight.Amber);
        AlarmReadinessEvaluator.Summary(items).Should().Be(ReadinessLight.Amber);
    }

    [Fact]
    public void A_time_limited_camera_gets_an_amber_item_naming_it_and_an_unlimited_one_gets_none()
    {
        var items = Evaluate(AllGood, [Profile(timeLimited: true), Profile()]);

        var limited = items.Where(item => item.Id.StartsWith(AlarmReadinessEvaluator.TimeLimitedIdPrefix, StringComparison.Ordinal)).ToList();
        limited.Should().ContainSingle().Which.Should().Match<ReadinessItem>(item =>
            item.Light == ReadinessLight.Amber && item.Detail.Contains("Nursery", StringComparison.Ordinal));
    }

    [Fact]
    public void The_notices_are_informational_and_never_colour_the_summary()
    {
        var items = Evaluate(AllGood, []);

        items.Where(item => item.Id is AlarmReadinessEvaluator.DetectionLimitId or AlarmReadinessEvaluator.QuietProblemsId or AlarmReadinessEvaluator.NotMedicalId)
            .Should().HaveCount(3).And.OnlyContain(item => item.Light == ReadinessLight.Info);
        AlarmReadinessEvaluator.Summary(items).Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void The_summary_is_the_worst_light_and_ignores_informational_items()
    {
        var facts = AllGood with { NotificationPolicyAccess = false, AlarmVolume = 0 };

        AlarmReadinessEvaluator.Summary(Evaluate(facts, [])).Should().Be(ReadinessLight.Red);
        AlarmReadinessEvaluator.Summary([new ReadinessItem("x", ReadinessLight.Info, "t", "d", null)]).Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void Every_red_item_has_a_fix_except_where_the_user_cannot_act()
    {
        var worst = AllGood with
        {
            NotificationsAllowed = false, FullScreenIntentAllowed = false, ExactAlarmsAllowed = false,
            IgnoringBatteryOptimizations = false, AlarmVolume = 0, Dnd = DndFilter.TotalSilence,
        };

        Evaluate(worst, []).Where(item => item.Light == ReadinessLight.Red)
            .Should().HaveCount(6).And.OnlyContain(item => item.Fix != null);
    }
}
