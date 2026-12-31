using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class DeviceFreshnessLabelTtlTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 18, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan SomeWindow = TimeSpan.FromMinutes(30);

    [Theory]
    [InlineData(0, "fresh")]
    [InlineData(1799, "fresh")]
    [InlineData(1800, "fresh")]
    [InlineData(1801, "stale")]
    public void A_window_decides_fresh_at_its_boundary_and_stale_one_second_later(int ageSeconds, string expected)
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddSeconds(-ageSeconds), Now, SomeWindow)
            .Should().Be(expected);

    [Fact]
    public void Offline_and_unknown_short_circuit_whatever_the_window()
    {
        DeviceFreshnessLabel.Compute(DeviceAvailability.Offline, Now, Now, SomeWindow).Should().Be("offline");
        DeviceFreshnessLabel.Compute(DeviceAvailability.Online, observedAtUtc: null, Now, SomeWindow).Should().Be("unknown");
        DeviceFreshnessLabel.Compute(DeviceAvailability.Offline, Now, Now, DeviceFreshnessLabel.NoSilenceWindow).Should().Be("offline");
        DeviceFreshnessLabel.Compute(DeviceAvailability.Online, observedAtUtc: null, Now, DeviceFreshnessLabel.NoSilenceWindow).Should().Be("unknown");
    }

    [Theory]
    [InlineData(DeviceAvailability.Online, true, "stale")]
    [InlineData(DeviceAvailability.Online, false, "fresh")]
    [InlineData(DeviceAvailability.Unknown, true, "stale")]
    [InlineData(DeviceAvailability.Offline, true, "offline")]
    public void A_lost_source_session_reads_stale_unless_the_device_is_offline(
        DeviceAvailability availability, bool sessionLost, string expected)
        => DeviceFreshnessLabel
            .Compute(availability, Now, Now, DeviceFreshnessLabel.NoSilenceWindow, sessionLost)
            .Should().Be(expected);

    [Fact]
    public void A_lost_source_session_reads_stale_for_a_device_that_never_reported()
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, observedAtUtc: null, Now, SomeWindow, sourceSessionLost: true)
            .Should().Be("stale");

    [Theory]
    [InlineData("light")]
    [InlineData("switch")]
    [InlineData("outlet")]
    [InlineData("camera")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("0")]
    public void A_device_that_reports_on_change_has_no_silence_window(string? deviceType)
        => DeviceFreshnessLabel.ResolveTtl(deviceType, new AutomationFreshnessOptions(), null)
            .Should().Be(DeviceFreshnessLabel.NoSilenceWindow);

    [Theory]
    [InlineData("switch")]
    [InlineData("outlet")]
    [InlineData("light")]
    public void A_healthy_actuator_silent_for_hours_reads_fresh_and_goes_offline_only_when_the_driver_says_so(string deviceType)
    {
        var window = DeviceFreshnessLabel.ResolveTtl(deviceType, new AutomationFreshnessOptions(), null);
        var eightHoursAgo = Now.AddHours(-8);

        DeviceFreshnessLabel.Compute(DeviceAvailability.Online, eightHoursAgo, Now, window).Should().Be("fresh");
        DeviceFreshnessLabel.Compute(DeviceAvailability.Offline, eightHoursAgo, Now, window).Should().Be("offline");
    }

    [Fact]
    public void A_non_positive_window_is_no_silence_rule_rather_than_instantly_stale()
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddDays(-3), Now, TimeSpan.FromSeconds(-5))
            .Should().Be("fresh");

    [Fact]
    public void Presence_label_ttl_defaults_to_three_of_the_throttled_gps_reporting_cycles()
    {
        var options = new AutomationFreshnessOptions();

        options.PresenceLabelTtlSeconds.Should().Be(900, "3 x GpsPollingPolicy.ThrottledInterval survives two missed reports");
        options.PresenceLabelTtl.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void Non_positive_presence_label_ttl_falls_back_to_the_900s_default(int configured)
        => new AutomationFreshnessOptions { PresenceLabelTtlSeconds = configured }
            .PresenceLabelTtl.Should().Be(TimeSpan.FromSeconds(900));

    [Theory]
    [InlineData("Phone")]
    [InlineData("Car")]
    [InlineData("Wearable")]
    [InlineData("GpsTracker")]
    [InlineData("External")]
    [InlineData("phone")]
    public void Presence_device_types_resolve_to_the_presence_ttl(string deviceType)
        => DeviceFreshnessLabel.ResolveTtl(deviceType, new AutomationFreshnessOptions(), null)
            .Should().Be(TimeSpan.FromMinutes(15));

    [Fact]
    public void A_phone_on_the_gps_throttle_reads_fresh_four_minutes_after_its_report()
    {
        var observed = Now.AddSeconds(-249);
        var options = new AutomationFreshnessOptions();

        DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, observed, Now, DeviceFreshnessLabel.ResolveTtl("Phone", options, null))
            .Should().Be("fresh", "the phone reported 4 minutes ago on a 5-minute cadence — that is healthy");
    }

    [Fact]
    public void A_presence_device_silent_past_its_own_window_still_goes_stale()
        => DeviceFreshnessLabel
            .Compute(DeviceAvailability.Online, Now.AddSeconds(-901), Now, DeviceFreshnessLabel.ResolveTtl("Phone", new AutomationFreshnessOptions(), null))
            .Should().Be("stale");

    private const int OneCadenceSeconds = 596;

    [Theory]
    [InlineData(600)]
    [InlineData(1800)]
    [InlineData(3600)]
    public void A_configured_sensor_window_decides_fresh_at_its_boundary_and_stale_one_second_later(int configured)
    {
        var options = new AutomationFreshnessOptions { SensorLabelTtlSeconds = configured };

        Label("sensor", configured, options).Should().Be("fresh");
        Label("sensor", configured + 1, options).Should().Be("stale");
    }

    [Fact]
    public void A_probe_on_its_normal_cadence_is_fresh_under_the_shipped_defaults()
        => Label("sensor", OneCadenceSeconds, new AutomationFreshnessOptions()).Should().Be("fresh");

    [Fact]
    public void A_sensor_window_tolerates_two_missed_reports_and_refuses_a_third()
    {
        var shipped = new AutomationFreshnessOptions();

        Label("sensor", 2 * OneCadenceSeconds, shipped).Should().Be("fresh", "one missed report is not a fault");
        Label("sensor", 5 * OneCadenceSeconds, shipped).Should().Be("stale", "a probe silent this long IS a fault");
    }

    [Fact]
    public void A_meaningless_configured_sensor_window_does_not_make_every_sensor_instantly_stale()
        => Label("sensor", OneCadenceSeconds, new AutomationFreshnessOptions { SensorLabelTtlSeconds = 0 })
            .Should().Be("fresh");

    [Theory]
    [InlineData("sensor")]
    [InlineData("Sensor")]
    [InlineData("SENSOR")]
    public void The_sensor_window_applies_whatever_casing_the_plugin_reported(string deviceType)
    {
        var options = new AutomationFreshnessOptions { SensorLabelTtlSeconds = 1800 };

        Label(deviceType, 600, options).Should().Be("fresh");
        Label(deviceType, 3600, options).Should().Be("stale");
    }

    [Fact]
    public void Each_device_class_answers_to_its_own_configured_window_and_not_another()
    {
        var options = new AutomationFreshnessOptions { PresenceLabelTtlSeconds = 200, SensorLabelTtlSeconds = 900 };

        Label("sensor", 500, options).Should().Be("fresh");
        Label("Phone", 500, options).Should().Be("stale");
        Label("light", 500, options).Should().Be("fresh", "a light has no window, so silence never makes it stale");
    }

    [Fact]
    public void The_health_decay_honours_the_same_sensor_window_as_the_label()
    {
        var options = new AutomationFreshnessOptions();
        var ttl = DeviceFreshnessLabel.ResolveTtl("sensor", options, null);

        SourceHealthPresentation
            .Compute(SourceHealth.Online, Now.AddSeconds(-OneCadenceSeconds), Now, ttl)
            .Should().Be(SourceHealth.Online, "a probe on its cadence is not degraded");

        SourceHealthPresentation
            .Compute(SourceHealth.Online, Now.AddSeconds(-5 * OneCadenceSeconds), Now, ttl)
            .Should().Be(SourceHealth.Degraded);
    }


    [Fact]
    public void A_per_device_window_overrides_the_one_its_type_would_have_used()
    {
        var options = new AutomationFreshnessOptions { PresenceLabelTtlSeconds = 900, SensorLabelTtlSeconds = 1800 };

        LabelWithOverride("sensor", 3000, 3600, options).Should().Be("fresh");
        LabelWithOverride("Phone", 3000, 3600, options).Should().Be("fresh");
        LabelWithOverride("light", 3000, 3600, options).Should().Be("fresh");
        LabelWithOverride("sensor", 3700, 3600, options).Should().Be("stale");
        LabelWithOverride("light", 3700, 3600, options).Should().Be("stale", "an operator window is an explicit opt-in for any type");
    }

    [Fact]
    public void A_per_device_window_can_also_tighten_a_device_its_type_would_have_relaxed()
    {
        LabelWithOverride("sensor", ageSeconds: 300, overrideSeconds: 60, options: new AutomationFreshnessOptions())
            .Should().Be("stale");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-60)]
    public void Without_a_usable_override_the_device_falls_back_to_its_type_window(int? configured)
    {
        var options = new AutomationFreshnessOptions();

        LabelWithOverride("sensor", OneCadenceSeconds, configured, options).Should().Be("fresh");
        LabelWithOverride("sensor", 5 * OneCadenceSeconds, configured, options).Should().Be("stale");
        LabelWithOverride("light", 5 * OneCadenceSeconds, configured, options).Should().Be("fresh");
    }

    [Fact]
    public void An_overridden_device_still_goes_stale_once_past_its_own_window()
        => LabelWithOverride("sensor", ageSeconds: 3601, overrideSeconds: 3600, options: new AutomationFreshnessOptions())
            .Should().Be("stale");

    [Theory]
    [InlineData("sensor")]
    [InlineData("Sensor")]
    [InlineData("Phone")]
    public void A_cadence_device_is_silent_only_once_past_the_long_window(string deviceType)
    {
        var options = new AutomationFreshnessOptions { SilentAfterSeconds = 3600 };

        DeviceFreshnessLabel.IsSilent(deviceType, null, Now.AddSeconds(-3600), Now, options).Should().BeFalse();
        DeviceFreshnessLabel.IsSilent(deviceType, null, Now.AddSeconds(-3601), Now, options).Should().BeTrue();
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("light")]
    [InlineData("outlet")]
    [InlineData("camera")]
    [InlineData(null)]
    public void A_device_that_reports_on_change_is_never_silent_however_old_its_last_report(string? deviceType)
        => DeviceFreshnessLabel.IsSilent(deviceType, null, Now.AddDays(-90), Now, new AutomationFreshnessOptions())
            .Should().BeFalse();

    [Fact]
    public void Silence_needs_an_observation_and_a_per_device_window_does_not_change_it()
    {
        var options = new AutomationFreshnessOptions();

        DeviceFreshnessLabel.IsSilent("sensor", null, observedAtUtc: null, Now, options).Should().BeFalse();
        DeviceFreshnessLabel.IsSilent("sensor", 60, Now.AddHours(-2), Now, options).Should().BeFalse();
    }

    [Theory]
    [InlineData("SmokeCoDetector", null)]
    [InlineData("SmokeCoDetector", 0)]
    [InlineData("GasDetector", null)]
    [InlineData("GasDetector", 0)]
    public void A_safety_sensor_without_its_own_window_is_never_silent(string deviceType, int? overrideSeconds)
        => DeviceFreshnessLabel.IsSilent(deviceType, overrideSeconds, Now.AddDays(-90), Now, new AutomationFreshnessOptions())
            .Should().BeFalse();

    [Theory]
    [InlineData("SmokeCoDetector")]
    [InlineData("gasdetector")]
    public void A_safety_sensor_with_a_window_is_silent_after_the_long_window_not_after_its_own(string deviceType)
    {
        var options = new AutomationFreshnessOptions();

        DeviceFreshnessLabel.IsSilent(deviceType, 3600, Now.AddHours(-2), Now, options).Should().BeFalse();
        DeviceFreshnessLabel.IsSilent(deviceType, 3600, Now.AddHours(-25), Now, options).Should().BeTrue();
    }

    [Fact]
    public void A_meaningless_silent_window_falls_back_to_a_usable_one()
    {
        var options = new AutomationFreshnessOptions { SilentAfterSeconds = 0 };

        DeviceFreshnessLabel.IsSilent("sensor", null, Now.AddMinutes(-5), Now, options).Should().BeFalse();
        DeviceFreshnessLabel.IsSilent("sensor", null, Now.AddDays(-30), Now, options).Should().BeTrue();
    }

    private static string LabelWithOverride(string deviceType, int ageSeconds, int? overrideSeconds, AutomationFreshnessOptions options)
        => DeviceFreshnessLabel.Compute(
            DeviceAvailability.Online,
            Now.AddSeconds(-ageSeconds),
            Now,
            DeviceFreshnessLabel.ResolveTtl(deviceType, options, overrideSeconds));

    private static string Label(string deviceType, int ageSeconds, AutomationFreshnessOptions options)
        => DeviceFreshnessLabel.Compute(
            DeviceAvailability.Online,
            Now.AddSeconds(-ageSeconds),
            Now,
            DeviceFreshnessLabel.ResolveTtl(deviceType, options, null));
}
