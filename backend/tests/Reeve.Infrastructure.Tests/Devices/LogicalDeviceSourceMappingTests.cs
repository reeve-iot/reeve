using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Infrastructure.Devices.Grains;

using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class LogicalDeviceSourceMappingTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private const string PresenceDeviceType = nameof(Reeve.Contracts.DeviceKind.Phone);

    [Fact]
    public void ToDto_reports_the_state_derived_instant_as_both_LastSeenAtUtc_and_LastHeardAtUtc()
    {
        var sourceRowLastSeen = Now - TimeSpan.FromDays(21);
        var stateLastSeen = Now - TimeSpan.FromSeconds(30);

        using var dbContext = ModelOnlyContext();
        var source = new DeviceSource(PluginInstanceId, "ext-live", "Light", "1.0", sourceRowLastSeen);
        dbContext.Attach(new LogicalDevice(Guid.NewGuid(), "Light", "Bulb", roomId: null, source, sourceRowLastSeen));
        dbContext.Attach(new DeviceCurrentState(source.Id, null, stateLastSeen, stateLastSeen));

        var dto = source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null);

        dto.LastSeenAtUtc.Should().Be(stateLastSeen,
            "a device that reports reads as seen just now, not as of its last health transition");
        dto.LastHeardAtUtc.Should().Be(stateLastSeen);
        dto.Health.Should().Be(ContractSourceHealth.Online,
            "a device heard from 30 s ago is live, however stale its health-report row is");
    }

    [Fact]
    public void ToDto_does_not_present_an_offline_source_as_just_seen_when_its_health_row_was_just_written()
    {
        var lastReport = Now - TimeSpan.FromHours(5);

        using var dbContext = ModelOnlyContext();
        var source = new DeviceSource(PluginInstanceId, "ext-lamp", "Light", null, lastReport);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", roomId: null, source, lastReport);
        dbContext.Attach(device);
        dbContext.Attach(new DeviceCurrentState(source.Id, null, lastReport, lastReport));
        device.RecordSourceHealth(source.Id, Reeve.Domain.Entities.SourceHealth.Offline, Now);

        var dto = source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null);

        dto.LastSeenAtUtc.Should().Be(lastReport);
        dto.Health.Should().Be(ContractSourceHealth.Offline);
    }

    [Fact]
    public void ToDto_falls_back_to_the_source_row_when_no_state_has_been_observed()
    {
        var discoveredAt = Now - TimeSpan.FromSeconds(30);
        var source = new DeviceSource(PluginInstanceId, "ext-new", "Light", null, discoveredAt);

        var dto = source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null);

        source.CurrentState.Should().BeNull("this case exists to pin the no-state-row branch");
        dto.LastHeardAtUtc.Should().Be(discoveredAt);
        dto.LastSeenAtUtc.Should().Be(discoveredAt);
    }

    [Fact]
    public void ToDto_judges_a_presence_device_against_the_presence_ttl_and_an_on_change_device_by_availability()
    {
        var heardAt = Now - TimeSpan.FromSeconds(400);
        var options = new AutomationFreshnessOptions { PresenceLabelTtlSeconds = 300 };

        var presence = new DeviceSource(PluginInstanceId, "ext-phone", PresenceDeviceType, null, heardAt);
        var ordinary = new DeviceSource(PluginInstanceId, "ext-switch", "Switch", null, heardAt);

        presence.ToDto(Now, options, Guid.Empty, UnwrittenDeviceStates.None, null).Health.Should().Be(ContractSourceHealth.Degraded,
            "a presence reporter silent past its own window presents a degraded source");
        ordinary.ToDto(Now, options, Guid.Empty, UnwrittenDeviceStates.None, null).Health.Should().Be(ContractSourceHealth.Online,
            "a device that reports on change is not degraded by silence; only its driver can say it is down");
    }

    [Fact]
    public void ToDto_carries_the_source_names_so_a_renamed_physical_device_shows_its_name_on_the_logical_device()
    {
        var source = new DeviceSource(PluginInstanceId, "ext-lamp", "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", roomId: null, source, Now);
        device.RecordSourceReportedName(source.Id, "Hall bulb", Now.AddSeconds(1));

        var beforeRename = source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null);
        device.RenameSource(source.Id, "Reading lamp", Now.AddSeconds(2));
        var afterRename = source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null);

        beforeRename.ReportedName.Should().Be("Hall bulb");
        beforeRename.DisplayName.Should().Be("Hall bulb", "without an override the reported name is shown");
        afterRename.FriendlyName.Should().Be("Reading lamp");
        afterRename.DisplayName.Should().Be("Reading lamp", "the user's name wins over the reported one");
    }

    [Fact]
    public void ToDto_display_name_falls_back_to_the_external_id_for_a_source_nobody_named()
    {
        var source = new DeviceSource(PluginInstanceId, "ext-unnamed", "Light", null, Now);

        source.ToDto(Now, new AutomationFreshnessOptions(), Guid.Empty, UnwrittenDeviceStates.None, null).DisplayName.Should().Be("ext-unnamed");
    }

    private static ReeveDbContext ModelOnlyContext() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=model-only;Database=model-only;Username=model-only;Password=model-only")
            .Options);
}
