using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceStateMessageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid active = Guid.NewGuid();
    private readonly Guid backup = Guid.NewGuid();

    [Fact]
    public void The_active_source_speaks_for_the_device()
    {
        var message = Of(Device("Light"), active, Now);

        var sent = message.Should().BeOfType<DeviceStateMessage.OfDevice>().Subject.Event;
        sent.DeviceSourceId.Should().Be(active);
        sent.Freshness.Should().Be("fresh");
        sent.LastSeenAtUtc.Should().Be(Now);
    }

    [Fact]
    public void A_backup_source_speaks_only_for_itself_with_its_own_health()
    {
        var message = Of(Device("Light", backupHealth: SourceHealth.Offline), backup, Now);

        var sent = message.Should().BeOfType<DeviceStateMessage.OfSource>().Subject.Event;
        sent.DeviceSourceId.Should().Be(backup);
        sent.Freshness.Should().Be("offline");
    }

    [Fact]
    public void A_backup_source_ages_by_its_own_type()
    {
        var message = Of(Device("Sensor", backupType: "Unknown"), backup, Now.AddHours(-1));

        message.Should().BeOfType<DeviceStateMessage.OfSource>().Subject.Event.Freshness.Should().Be("fresh");
    }

    [Fact]
    public void An_offline_active_source_reads_offline_however_recently_it_was_heard()
    {
        var message = Of(Device("Light", activeHealth: SourceHealth.Offline), active, Now);

        Sent(message).Freshness.Should().Be("offline");
    }

    [Fact]
    public void A_source_never_heard_is_unknown_and_carries_the_time_of_the_message()
    {
        var sent = Sent(Of(Device("Sensor"), active, lastSeen: null));

        sent.Freshness.Should().Be("unknown");
        sent.LastSeenAtUtc.Should().Be(Now);
        sent.Silent.Should().BeFalse();
    }

    [Theory]
    [InlineData("Sensor", true, "stale")]
    [InlineData("Light", false, "fresh")]
    public void Only_a_device_with_a_reporting_cadence_goes_silent(string deviceType, bool silent, string freshness)
    {
        var sent = Sent(Of(Device(deviceType), active, Now.AddDays(-30)));

        sent.Silent.Should().Be(silent);
        sent.Freshness.Should().Be(freshness);
    }

    [Theory]
    [InlineData("SmokeCoDetector", 3600, true)]
    [InlineData("GasDetector", 3600, true)]
    [InlineData("GasDetector", null, false)]
    public void A_quiet_detector_goes_silent_only_with_a_window_of_its_own(string deviceType, int? windowSeconds, bool silent)
    {
        var device = Device(deviceType, windowSeconds: windowSeconds);

        Sent(Of(device, active, Now.AddHours(-25))).Silent.Should().Be(silent);
    }

    [Fact]
    public void A_lost_plugin_session_reads_stale()
    {
        var sent = Sent(Of(Device("Light"), active, Now, sessionLost: true));

        sent.Freshness.Should().Be("stale");
    }

    private static DeviceStateChangedEvent Sent(DeviceStateMessage message) =>
        message.Should().BeOfType<DeviceStateMessage.OfDevice>().Subject.Event;

    private static DeviceStateMessage Of(DeviceFacts device, Guid speaker, DateTimeOffset? lastSeen, bool sessionLost = false) =>
        DeviceStateMessage.Of(
            device, new SpokenState(speaker, null, null, Now, lastSeen, lastSeen), Now, new AutomationFreshnessOptions(), sessionLost);

    private DeviceFacts Device(
        string deviceType,
        SourceHealth activeHealth = SourceHealth.Online,
        SourceHealth backupHealth = SourceHealth.Online,
        string? backupType = null,
        int? windowSeconds = null)
    {
        DeviceSourceFacts[] sources =
        [
            new(active, Guid.NewGuid(), "main", deviceType, activeHealth, 0, null),
            new(backup, Guid.NewGuid(), "backup", backupType ?? deviceType, backupHealth, 1, null),
        ];
        return new DeviceFacts
        {
            Id = Guid.NewGuid(),
            DeviceType = deviceType,
            RetiredAtUtc = null,
            FreshnessTtlSecondsOverride = windowSeconds,
            Sources = sources,
            ActiveSource = sources[0],
        };
    }
}
