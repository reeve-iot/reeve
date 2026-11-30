using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateParkAnomaliesTests
{
    private static readonly PluginUpdateAnomaly Hosts =
        new(PluginAnomalyCodes.HostsChanged, PluginAnomalySeverity.Warning, "api.example.com", "api.example.com,cloud.example.com");

    private static readonly PluginUpdateAnomaly DeviceTypes =
        new(PluginAnomalyCodes.DeviceTypesNeedChoice, PluginAnomalySeverity.Warning, "none", "all");

    private const string StoredByPostgres = """
        [{"Code": "hosts_changed", "Previous": "api.example.com", "Severity": "warning", "Candidate": "api.example.com,cloud.example.com"}, {"Code": "device_types_need_choice", "Previous": "none", "Severity": "warning", "Candidate": "all"}]
        """;

    [Fact]
    public void A_hold_read_back_from_jsonb_with_the_same_entries_is_not_rewritten()
    {
        AutoUpdateParkAnomalies.Refresh(StoredByPostgres, [Hosts, DeviceTypes]).Should().BeNull();
        AutoUpdateParkAnomalies.Refresh(StoredByPostgres, [DeviceTypes, Hosts]).Should().BeNull();
    }

    [Fact]
    public void A_hold_whose_entries_changed_is_rewritten()
    {
        var changed = Hosts with { Candidate = "api.example.com,other.example.com" };

        AutoUpdateParkAnomalies.Codes(AutoUpdateParkAnomalies.Refresh(StoredByPostgres, [changed, DeviceTypes]))
            .Should().BeEquivalentTo([PluginAnomalyCodes.HostsChanged, PluginAnomalyCodes.DeviceTypesNeedChoice]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_refresh_replaces_the_grant_judgements_and_keeps_the_other_entries(bool deviceTypesStillHeld)
    {
        const string stored = """
            [{"Code": "hosts_changed", "Previous": null, "Severity": "warning", "Candidate": "api.example.com"}, {"Code": "security_escalation", "Previous": null, "Severity": "critical", "Candidate": "privileged"}, {"Code": "device_types_need_choice", "Previous": "none", "Severity": "warning", "Candidate": "all"}]
            """;

        var refreshed = AutoUpdateParkAnomalies.Refresh(stored, deviceTypesStillHeld ? [DeviceTypes] : []);

        AutoUpdateParkAnomalies.Codes(refreshed).Should().BeEquivalentTo(deviceTypesStillHeld
            ? [PluginAnomalyCodes.DeviceTypesNeedChoice, "security_escalation"]
            : ["security_escalation"]);
    }

    [Fact]
    public void A_refresh_that_would_leave_nothing_to_hold_leaves_the_hold_to_the_install()
    {
        AutoUpdateParkAnomalies.Refresh(StoredByPostgres, []).Should().BeNull();
    }
}
