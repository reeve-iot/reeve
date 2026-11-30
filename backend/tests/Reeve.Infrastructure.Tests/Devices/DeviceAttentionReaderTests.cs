using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceAttentionReaderTests
{
    private static readonly Guid Simulator = Guid.NewGuid();
    private static readonly Guid Zigbee = Guid.NewGuid();
    private static readonly Guid Disabled = Guid.NewGuid();
    private static readonly IReadOnlySet<Guid> Enabled = new HashSet<Guid> { Simulator, Zigbee };

    [Fact]
    public void Online_devices_of_an_enabled_plugin_whose_session_is_lost_need_attention_before_the_grace_ends()
    {
        DeviceAttentionRow[] devices = [.. Enumerable.Range(0, 44).Select(_ => Device(Source(Simulator, SourceHealth.Online)))];

        DeviceAttentionReader.Classify(devices, Enabled, new HashSet<Guid> { Simulator })
            .Should().Be(new DevicesAttention(44, SourceLost: 44, ReportedOffline: 0));
    }

    [Fact]
    public void Devices_the_host_recorded_offline_for_an_enabled_plugins_outage_need_attention()
    {
        DeviceAttentionRow[] devices = [Device(Source(Simulator, SourceHealth.Offline, offlineByHost: true))];

        DeviceAttentionReader.Classify(devices, Enabled, new HashSet<Guid>())
            .Should().Be(new DevicesAttention(1, SourceLost: 1, ReportedOffline: 0));
    }

    [Fact]
    public void A_disabled_instances_devices_count_nowhere()
    {
        DeviceAttentionRow[] devices =
        [
            Device(Source(Disabled, SourceHealth.Offline, offlineByHost: true)),
            Device(Source(Disabled, SourceHealth.Online)),
        ];

        DeviceAttentionReader.Classify(devices, Enabled, new HashSet<Guid> { Disabled })
            .Should().Be(new DevicesAttention(2, SourceLost: 0, ReportedOffline: 0));
    }

    [Fact]
    public void A_device_offline_by_its_own_report_is_counted_apart_and_never_needs_attention()
    {
        DeviceAttentionRow[] devices = [Device(Source(Zigbee, SourceHealth.Offline)), Device(Source(Zigbee, SourceHealth.Online))];

        DeviceAttentionReader.Classify(devices, Enabled, new HashSet<Guid>())
            .Should().Be(new DevicesAttention(2, SourceLost: 0, ReportedOffline: 1));
    }

    [Fact]
    public void A_device_that_failed_over_to_a_reachable_source_is_fine()
    {
        DeviceAttentionRow[] devices = [Device(Source(Simulator, SourceHealth.Offline, offlineByHost: true, priority: 0), Source(Zigbee, SourceHealth.Online, priority: 1))];

        DeviceAttentionReader.Classify(devices, Enabled, new HashSet<Guid> { Simulator })
            .Should().Be(new DevicesAttention(1, SourceLost: 0, ReportedOffline: 0));
    }

    private static DeviceAttentionSource Source(Guid instanceId, SourceHealth health, bool offlineByHost = false, int priority = 0) =>
        new(Guid.NewGuid(), health, priority, instanceId, offlineByHost);

    private static DeviceAttentionRow Device(params DeviceAttentionSource[] sources) =>
        new(Guid.NewGuid(), FailoverPolicy.PreferPrimary, null, sources);
}
