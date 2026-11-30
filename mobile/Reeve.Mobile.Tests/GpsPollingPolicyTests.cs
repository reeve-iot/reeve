using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class GpsPollingPolicyTests
{
    [Fact]
    public void ComputeDelay_returns_normal_when_battery_ok_and_moving()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.80, isCharging: false, lastKnownLocation: movingLocation);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_returns_throttled_when_battery_low_and_not_charging()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.15, isCharging: false, lastKnownLocation: movingLocation);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_returns_normal_when_battery_low_but_charging()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.15, isCharging: true, lastKnownLocation: movingLocation);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_returns_throttled_when_device_is_stationary()
    {
        var policy = new GpsPollingPolicy();
        var stationaryLocation = new LocationInfo(52.0, 21.0, Speed: 0.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: stationaryLocation);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_returns_normal_when_speed_is_unknown_and_there_is_no_earlier_fix()
    {
        var policy = new GpsPollingPolicy();
        var noSpeedLocation = new LocationInfo(52.0, 21.0, Speed: null);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: noSpeedLocation);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_returns_normal_when_speed_is_unknown_but_the_fix_moved()
    {
        var policy = new GpsPollingPolicy();
        var previous = new LocationInfo(52.0, 21.0, Speed: null);
        var current = new LocationInfo(52.0006, 21.0, Speed: null);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: current, previousLocation: previous);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_returns_throttled_when_speed_is_unknown_and_the_fix_barely_moved()
    {
        var policy = new GpsPollingPolicy();
        var previous = new LocationInfo(52.0, 21.0, Speed: null);
        var current = new LocationInfo(52.0002, 21.0, Speed: null);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: current, previousLocation: previous);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_does_not_read_gps_jitter_wider_than_the_fix_accuracy_as_motion()
    {
        var policy = new GpsPollingPolicy();
        var previous = new LocationInfo(52.0, 21.0, Accuracy: 99.0, Speed: null);
        var current = new LocationInfo(52.0006, 21.0, Accuracy: 99.0, Speed: null);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: current, previousLocation: previous);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_still_throttles_a_fix_that_positively_reports_zero_speed()
    {
        var policy = new GpsPollingPolicy();
        var previous = new LocationInfo(52.0, 21.0, Speed: 0.0);
        var current = new LocationInfo(52.0006, 21.0, Speed: 0.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.90, isCharging: false, lastKnownLocation: current, previousLocation: previous);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_low_battery_still_outranks_a_moving_fix_with_unknown_speed()
    {
        var policy = new GpsPollingPolicy();
        var previous = new LocationInfo(52.0, 21.0, Speed: null);
        var current = new LocationInfo(52.01, 21.0, Speed: null);

        var delay = policy.ComputeDelay(batteryLevel: 0.15, isCharging: false, lastKnownLocation: current, previousLocation: previous);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_returns_throttled_when_battery_exactly_at_threshold()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var atThreshold = policy.ComputeDelay(
            batteryLevel: GpsPollingPolicy.LowBatteryThreshold,
            isCharging: false,
            lastKnownLocation: movingLocation);

        atThreshold.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_returns_throttled_when_battery_just_below_threshold()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(
            batteryLevel: GpsPollingPolicy.LowBatteryThreshold - 0.01,
            isCharging: false,
            lastKnownLocation: movingLocation);

        delay.Should().Be(GpsPollingPolicy.ThrottledInterval);
    }

    [Fact]
    public void ComputeDelay_returns_normal_when_no_last_location_and_battery_ok()
    {
        var policy = new GpsPollingPolicy();

        var delay = policy.ComputeDelay(batteryLevel: 0.80, isCharging: false, lastKnownLocation: null);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }

    [Fact]
    public void ComputeDelay_uses_configured_normal_interval()
    {
        var customInterval = TimeSpan.FromSeconds(45);
        var policy = new GpsPollingPolicy { NormalInterval = customInterval };
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(batteryLevel: 0.80, isCharging: false, lastKnownLocation: movingLocation);

        delay.Should().Be(customInterval);
    }

    [Fact]
    public void ComputeDelay_unknown_battery_level_does_not_trigger_throttle()
    {
        var policy = new GpsPollingPolicy();
        var movingLocation = new LocationInfo(52.0, 21.0, Speed: 5.0);

        var delay = policy.ComputeDelay(batteryLevel: -1, isCharging: false, lastKnownLocation: movingLocation);

        delay.Should().Be(GpsPollingPolicy.DefaultInterval);
    }
}
