using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using IssueSeverity = Reeve.Domain.Entities.IssueSeverity;
using Reeve.Domain.Permissions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemStatusDecisionsTests
{
    [Fact]
    public void Box_filter_returns_only_boxes_for_permissions_the_viewer_holds()
    {
        var visible = SystemStatusBoxAccess.Filter(new HashSet<string>([PermissionCodes.SecretsBind], StringComparer.Ordinal));

        visible.Should().Contain("security").And.Contain("certificates");
        visible.Should().NotContain("cluster").And.NotContain("plugins").And.NotContain("workloads");
    }

    [Theory]
    [InlineData(PermissionCodes.HomeManage, new[] { "cluster", "delivery", "certificates" })]
    [InlineData(PermissionCodes.IntegrationsManage, new[] { "plugins", "workloads", "gateway", "version", "certificates" })]
    [InlineData(PermissionCodes.SecretsBind, new[] { "security", "secrets", "certificates" })]
    [InlineData(PermissionCodes.AutomationsManage, new[] { "automations" })]
    [InlineData(PermissionCodes.DevicesManage, new[] { "devices" })]
    [InlineData(PermissionCodes.EgressView, new[] { "egress" })]
    public void Each_permission_sees_exactly_its_status_boxes(string permission, string[] expected)
    {
        SystemStatusBoxAccess.Filter(new HashSet<string>([permission], StringComparer.Ordinal))
            .Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void An_unavailable_box_is_named_in_the_incomplete_suffix_beside_silent_replicas()
    {
        SystemStatusBox[] boxes = [new("cluster", "Ok", "3 replicas"), new("delivery", "Unavailable", "unreadable")];

        SystemStatusDecisions.WithIncomplete("All clear", ["reeve-1"], boxes)
            .Should().Be("All clear · status incomplete: reeve-1, delivery");
    }

    [Fact]
    public void A_complete_status_keeps_its_line()
    {
        SystemStatusDecisions.WithIncomplete("All clear", [], [new SystemStatusBox("cluster", "Ok", "3 replicas")])
            .Should().Be("All clear");
    }

    private static readonly IReadOnlyDictionary<string, int> NoHostedAlerts = new Dictionary<string, int>(StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> EveryPermission =
        new HashSet<string>(PermissionCodes.All, StringComparer.Ordinal);

    public static TheoryData<string> EveryBox()
    {
        var data = new TheoryData<string>();
        foreach (var id in SystemStatusBoxAccess.Filter(EveryPermission)) data.Add(id);
        return data;
    }

    private static readonly AlertAttentionTally NoAlerts = new(0, 0, 0);

    private static readonly IReadOnlyDictionary<string, AlertKindSeverities> NoOpenAlerts =
        new Dictionary<string, AlertKindSeverities>(StringComparer.Ordinal);

    private const string SafeMode = "cluster.safe_mode";
    private const string StartRefused = "cluster.start_refused";

    private static IReadOnlyList<IssueSeverity> OwnFacts(IReadOnlyList<SystemStatusBox> built, IReadOnlyDictionary<string, int>? counts,
        IReadOnlyDictionary<string, AlertKindSeverities>? severities)
    {
        var final = counts is null ? built.ToArray() : built.Select(box => SystemStatusHostedAlerts.Apply(box, counts)).ToArray();
        return SystemStatusDecisions.OwnFactSeverities(final, SystemStatusDecisions.OwnFactBoxes(built, SystemStatusDecisions.AlertOnlyBoxes), counts, severities);
    }

    [Fact]
    public void A_home_whose_plugin_lost_every_device_does_not_read_all_clear()
    {
        SystemStatusBox[] built = [new("devices", "Attention", SystemStatusDecisions.DevicesFact(new DevicesAttention(44, SourceLost: 44, ReportedOffline: 0)))];

        var line = SystemStatusDecisions.StatusLine(NoAlerts, OwnFacts(built, new Dictionary<string, int>(), NoOpenAlerts));

        line.Should().Be("1 item needs attention: 1 warning");
        built[0].Fact.Should().Be("44 of 44 devices unreachable: their plugin or its session is down");
    }

    [Fact]
    public void Devices_offline_by_their_own_report_are_named_but_the_fact_stays_clear()
    {
        SystemStatusDecisions.DevicesFact(new DevicesAttention(44, SourceLost: 0, ReportedOffline: 3))
            .Should().Be("No devices unreachable · 3 devices offline by their own report");
        SystemStatusDecisions.DevicesFact(new DevicesAttention(44, SourceLost: 0, ReportedOffline: 0)).Should().Be("No devices unreachable");
    }

    [Fact]
    public void The_plugins_box_lists_unhealthy_instances_that_no_fault_or_secret_wait_already_names()
    {
        var failed = Guid.NewGuid();
        var faulted = Guid.NewGuid();
        var unconfigured = Guid.NewGuid();
        var health = new Dictionary<Guid, ComposedPluginHealth>
        {
            [failed] = new(PluginHealthStatus.Unhealthy, "Workload 'simulator' is Failed.", null, PluginHealthCause.Workload),
            [faulted] = new(PluginHealthStatus.Faulted, "load failed", "backend-1"),
            [unconfigured] = new(PluginHealthStatus.NotConfigured, "Set the broker address.", "backend-0"),
            [Guid.NewGuid()] = new(PluginHealthStatus.Healthy, "Ready.", "backend-0"),
            [Guid.NewGuid()] = new(PluginHealthStatus.Unknown, "Instance is not running.", "backend-0"),
        };

        var unhealthy = SystemStatusDecisions.UnhealthyPlugins(health, new HashSet<Guid> { faulted });

        unhealthy.Should().BeEquivalentTo(new[]
        {
            new SystemPluginHealthIssue(null, failed, "Unhealthy", "Workload 'simulator' is Failed.", "Workload"),
            new SystemPluginHealthIssue("backend-0", unconfigured, "NotConfigured", "Set the broker address.", "Plugin"),
        });
    }

    [Fact]
    public void An_issue_whose_cause_is_the_pool_carries_the_string_Pool()
    {
        var instance = Guid.NewGuid();
        var health = new Dictionary<Guid, ComposedPluginHealth>
        {
            [instance] = new(PluginHealthStatus.Faulted, "The pool 'default' that runs this plugin is not running.", null, PluginHealthCause.Pool),
        };

        SystemStatusDecisions.UnhealthyPlugins(health, new HashSet<Guid>()).Should().ContainSingle()
            .Which.Cause.Should().Be("Pool");
    }

    [Fact]
    public void A_fault_of_an_instance_whose_cause_is_the_pool_is_listed_once_as_unhealthy_with_that_cause()
    {
        var pooled = Guid.NewGuid();
        var health = new Dictionary<Guid, ComposedPluginHealth>
        {
            [pooled] = new(PluginHealthStatus.Faulted, "The pool 'default' that runs this plugin is not running.", null, PluginHealthCause.Pool),
        };

        var lists = SystemStatusDecisions.PluginLists([pooled], [], health, fault => fault);

        lists.Faults.Should().BeEmpty();
        lists.Unhealthy.Should().Equal(new SystemPluginHealthIssue(null, pooled, "Faulted", "The pool 'default' that runs this plugin is not running.", "Pool"));
    }

    [Fact]
    public void A_fault_of_an_instance_with_another_cause_stays_a_fault_and_hides_the_unhealthy_entry()
    {
        var failed = Guid.NewGuid();
        var health = new Dictionary<Guid, ComposedPluginHealth>
        {
            [failed] = new(PluginHealthStatus.Faulted, "load failed", "backend-1"),
        };

        var lists = SystemStatusDecisions.PluginLists([failed], [], health, fault => fault);

        lists.Faults.Should().Equal(failed);
        lists.Unhealthy.Should().BeEmpty();
    }

    [Fact]
    public void A_fault_of_an_instance_the_health_read_does_not_cover_stays_a_fault()
    {
        var uncovered = Guid.NewGuid();

        SystemStatusDecisions.PluginLists([uncovered], [], new Dictionary<Guid, ComposedPluginHealth>(), fault => fault).Faults.Should().Equal(uncovered);
    }

    [Fact]
    public void An_instance_waiting_for_a_secret_is_not_listed_again_as_unhealthy()
    {
        var waiting = Guid.NewGuid();
        var health = new Dictionary<Guid, ComposedPluginHealth>
        {
            [waiting] = new(PluginHealthStatus.Faulted, "The pool 'default' that runs this plugin is not running.", null, PluginHealthCause.Pool),
        };

        var lists = SystemStatusDecisions.PluginLists(Array.Empty<Guid>(), [waiting], health, fault => fault);

        lists.Unhealthy.Should().BeEmpty();
    }

    private static SystemStatusBox SafeModeCluster() =>
        new("cluster", SystemStatusDecisions.ClusterState(safeModeReplicas: 1, failingBoots: 0, attentionAlerts: 0, recentRefusals: 0), "1 replica in safe mode");

    [Theory]
    [MemberData(nameof(EveryBox))]
    public void A_box_in_attention_keeps_the_headline_from_reading_all_clear(string boxId)
    {
        var fromAlerts = SystemStatusDecisions.AlertOnlyBoxes.Contains(boxId);
        var counts = fromAlerts ? new Dictionary<string, int> { [StatusBoxCatalog.KindsOf(boxId)[0].Code] = 1 } : new Dictionary<string, int>();
        SystemStatusBox[] built = [.. SystemStatusBoxAccess.Filter(EveryPermission)
            .Select(id => new SystemStatusBox(id, id == boxId ? "Attention" : "Ok", "As read"))];

        SystemStatusDecisions.StatusLine(fromAlerts ? new AlertAttentionTally(0, 0, 1) : NoAlerts, OwnFacts(built, counts, NoOpenAlerts))
            .Should().Be("1 item needs attention: 1 warning");
    }

    [Fact]
    public void Healthy_and_informational_boxes_with_no_alert_read_all_clear()
    {
        SystemStatusBox[] boxes = [new("version", "Ok", "5.4.1 on every replica"), new("certificates", "Information", "Expires in 20 days")];

        SystemStatusDecisions.StatusLine(NoAlerts, OwnFacts(boxes, NoHostedAlerts, NoOpenAlerts)).Should().Be("All clear");
    }

    [Fact]
    public void An_acknowledged_alert_whose_condition_persists_leaves_its_box_counted_at_the_alerts_severity()
    {
        var severities = new Dictionary<string, AlertKindSeverities> { [SafeMode] = new(IssueSeverity.Critical, null) };

        SystemStatusDecisions.StatusLine(NoAlerts, OwnFacts([SafeModeCluster()], NoHostedAlerts, severities))
            .Should().Be("1 item needs attention: 1 critical");
    }

    [Fact]
    public void A_critical_fact_counts_as_critical_beside_a_lesser_alert_under_the_same_box()
    {
        var counts = new Dictionary<string, int> { [StartRefused] = 1 };
        var severities = new Dictionary<string, AlertKindSeverities>
        {
            [SafeMode] = new(IssueSeverity.Critical, null),
            [StartRefused] = new(IssueSeverity.Warning, IssueSeverity.Warning),
        };

        SystemStatusDecisions.StatusLine(new AlertAttentionTally(0, 0, 1), OwnFacts([SafeModeCluster()], counts, severities))
            .Should().Be("2 items need attention: 1 critical, 1 warning");
    }

    [Fact]
    public void A_box_whose_alert_already_counts_its_severity_is_not_counted_twice()
    {
        var counts = new Dictionary<string, int> { [SafeMode] = 1 };
        var severities = new Dictionary<string, AlertKindSeverities> { [SafeMode] = new(IssueSeverity.Critical, IssueSeverity.Critical) };

        SystemStatusDecisions.StatusLine(new AlertAttentionTally(1, 0, 0), OwnFacts([SafeModeCluster()], counts, severities))
            .Should().Be("1 item needs attention: 1 critical");
    }

    [Fact]
    public void A_box_built_from_its_alerts_counts_through_them_only_even_beside_an_acknowledged_worse_one()
    {
        var kinds = StatusBoxCatalog.KindsOf("automations");
        var counts = new Dictionary<string, int> { [kinds[0].Code] = 1 };
        var severities = new Dictionary<string, AlertKindSeverities> { [kinds[0].Code] = new(IssueSeverity.Critical, IssueSeverity.Warning) };

        SystemStatusDecisions.StatusLine(new AlertAttentionTally(0, 0, 1), OwnFacts([new SystemStatusBox("automations", "Attention", "1 item needs attention")], counts, severities))
            .Should().Be("1 item needs attention: 1 warning");
    }

    [Fact]
    public void A_box_that_asks_for_attention_only_because_of_its_alerts_is_not_counted_twice()
    {
        var kind = AlertKindCatalog.All.Values.First(definition => definition.BoxId == "cluster");
        var counts = new Dictionary<string, int> { [kind.Code] = 2 };

        OwnFacts([new SystemStatusBox("cluster", "Ok", "3 replicas running")], counts, NoOpenAlerts).Should().BeEmpty();
    }

    [Fact]
    public void Unread_severities_count_a_box_with_no_needing_alert_at_warning_and_keep_the_tally()
    {
        SystemStatusDecisions.StatusLine(new AlertAttentionTally(0, 1, 0), OwnFacts([SafeModeCluster()], NoHostedAlerts, null))
            .Should().Be("2 items need attention: 1 error, 1 warning");
    }

    [Fact]
    public void Unread_alerts_say_so_whatever_the_boxes_say()
    {
        SystemStatusDecisions.StatusLine(null, [IssueSeverity.Warning]).Should().Be("Alert status is unavailable");
    }

    [Fact]
    public void A_box_needing_attention_still_counts_when_the_per_kind_alert_counts_could_not_be_read()
    {
        OwnFacts([new SystemStatusBox("version", "Attention", "split")], null, NoOpenAlerts).Should().Equal(IssueSeverity.Warning);
    }

    [Fact]
    public void The_severities_are_read_only_for_a_box_on_its_own_facts_that_hosts_alert_kinds()
    {
        SystemStatusBox[] version = [new("version", "Attention", "split")];
        SystemStatusBox[] cluster = [SafeModeCluster()];

        SystemStatusDecisions.NeedsSeverities(version, SystemStatusDecisions.OwnFactBoxes(version, SystemStatusDecisions.AlertListBoxes)).Should().BeFalse();
        SystemStatusDecisions.NeedsSeverities(cluster, SystemStatusDecisions.OwnFactBoxes(cluster, SystemStatusDecisions.AlertListBoxes)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, IssueSeverity.Warning)]
    [InlineData(IssueSeverity.Info, IssueSeverity.Warning)]
    [InlineData(IssueSeverity.Error, IssueSeverity.Error)]
    [InlineData(IssueSeverity.Critical, IssueSeverity.Critical)]
    public void A_box_condition_counts_at_its_worst_open_alert_and_never_below_warning(IssueSeverity? worst, IssueSeverity expected) =>
        SystemStatusDecisions.OwnFactSeverity(worst).Should().Be(expected);

    [Fact]
    public void A_box_needing_attention_beside_alerts_elsewhere_adds_its_count_to_their_split()
    {
        var kind = AlertKindCatalog.All.Values.First(definition => definition.BoxId == "automations");
        var counts = new Dictionary<string, int> { [kind.Code] = 1 };
        SystemStatusBox[] built = [new("version", "Attention", "Replicas are running different Reeve versions"), new("automations", "Attention", "1 item needs attention")];

        SystemStatusDecisions.StatusLine(new AlertAttentionTally(1, 0, 0), OwnFacts(built, counts, NoOpenAlerts))
            .Should().Be("2 items need attention: 1 critical, 1 warning");
    }

    [Theory]
    [InlineData(1, "1 item needs attention")]
    [InlineData(2, "2 items need attention")]
    public void Attention_phrase_agrees_with_the_count(int count, string expected) =>
        SystemStatusDecisions.AttentionPhrase(count).Should().Be(expected);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Delivery_fact_counts_the_sinks_in_the_right_number(int count)
    {
        var fact = SystemStatusDecisions.DeliveryFact(count, "Warning", null);

        if (count == 0) fact.Should().Be("Off");
        else
        {
            fact.Should().StartWith($"{count} ").And.Contain("Warning");
            (count == 1 ? fact.Contains("sinks") : fact.Contains("sink,")).Should().BeFalse();
        }
    }

    [Fact]
    public void Delivery_fact_adds_the_last_failure_time_in_readable_form_after_the_plain_fact()
    {
        var failure = new DateTimeOffset(2026, 10, 10, 12, 30, 0, TimeSpan.FromHours(2));
        var plain = SystemStatusDecisions.DeliveryFact(1, "Critical", null);

        var fact = SystemStatusDecisions.DeliveryFact(1, "Critical", failure);

        fact.Should().StartWith(plain).And.Contain("10:30", "the time is given in UTC").And.NotContain("T10:30");
    }

    [Theory]
    [InlineData(1, "1 replica")]
    [InlineData(2, "2 replicas")]
    public void Replica_count_agrees_with_the_count(int count, string expected) =>
        SystemStatusDecisions.ReplicaCount(count).Should().Be(expected);

    [Theory]
    [InlineData(0, "0 volumes")]
    [InlineData(1, "1 volume")]
    [InlineData(3, "3 volumes")]
    public void A_counted_noun_agrees_with_its_count(int count, string expected) =>
        SystemStatusDecisions.Count(count, "volume").Should().Be(expected);

    [Fact]
    public void A_counted_noun_takes_a_given_irregular_plural() =>
        SystemStatusDecisions.Count(2, "entry", "entries").Should().Be("2 entries");

    [Fact]
    public void Gateway_is_not_added_for_a_viewer_without_integrations_manage()
    {
        var visible = SystemStatusBoxAccess.Filter(new HashSet<string>([PermissionCodes.SecretsBind], StringComparer.Ordinal));

        visible.Should().NotContain("gateway");
    }

    [Fact]
    public void Recovery_identity_drives_self_checks()
    {
        var identity = new RecoveryReplicaIdentity("host");

        ReplicaIds.IsSelf("host", identity).Should().BeTrue();
        ReplicaIds.IsSelf("host-process-guid", identity).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, "Ok")]
    [InlineData(1, 0, "Attention")]
    [InlineData(0, 1, "Attention")]
    public void Cluster_box_state_includes_safe_mode_and_failing_boots(int safeMode, int failed, string expected) =>
        SystemStatusDecisions.ClusterState(safeMode, failed, attentionAlerts: 0, recentRefusals: 0).Should().Be(expected);

    [Fact]
    public void A_recent_refusal_sets_cluster_box_to_attention() =>
        SystemStatusDecisions.ClusterState(safeModeReplicas: 0, failingBoots: 0, attentionAlerts: 0, recentRefusals: 1).Should().Be("Attention");

    [Fact]
    public void Open_cluster_error_alert_sets_cluster_box_to_attention() =>
        SystemStatusDecisions.ClusterState(safeModeReplicas: 0, failingBoots: 0, attentionAlerts: 1, recentRefusals: 0).Should().Be("Attention");

    [Theory]
    [InlineData(true, 0, "Ok")]
    [InlineData(true, 1, "Attention")]
    [InlineData(true, 2, "Attention")]
    [InlineData(false, 0, "Unavailable")]
    public void Report_box_state_uses_store_read_and_report_faults(bool readable, int unhealthy, string expected) =>
        SystemStatusDecisions.ReportBoxState(readable, 0, unhealthy).Should().Be(expected);

    [Fact]
    public void Missing_replica_reports_leave_boxes_readable_but_an_unreadable_store_is_unavailable()
    {
        var expectedReplicas = new[] { "node-a", "node-b" };
        var reportedReplicas = new[] { "node-a" };
        expectedReplicas.Except(reportedReplicas).Should().ContainSingle();
        SystemStatusDecisions.ReportBoxState(redisReadable: true, missingReports: 1, unhealthyItems: 0).Should().Be("Ok");
        SystemStatusDecisions.ReportBoxState(redisReadable: false, missingReports: 0, unhealthyItems: 0).Should().Be("Unavailable");
    }

    [Theory]
    [InlineData(false, false, "Ok")]
    [InlineData(false, true, "Information")]
    [InlineData(true, true, "Attention")]
    [InlineData(true, false, "Attention")]
    public void Certificate_box_state_distinguishes_expiry_from_upcoming_expiry(bool invalid, bool expiring, string expected) =>
        SystemStatusDecisions.CertificateState(invalid, expiring).Should().Be(expected);

    [Theory]
    [InlineData(PermissionCodes.IntegrationsManage, true, false)]
    [InlineData(PermissionCodes.SecretsBind, false, true)]
    public void Certificate_items_are_gated_by_their_source(string permission, bool hostCa, bool providerCa)
    {
        var permissions = new HashSet<string>([permission], StringComparer.Ordinal);
        SystemStatusDecisions.IncludeHostCa(permissions).Should().Be(hostCa);
        SystemStatusDecisions.IncludeProviderCa(permissions).Should().Be(providerCa);
    }

    [Theory]
    [InlineData(0, "Ok")]
    [InlineData(1, "Information")]
    [InlineData(3, "Information")]
    public void Key_ring_box_reports_older_wrapping_keys_as_information(int oldKeys, string expected) =>
        SystemStatusDecisions.KeyRingState(oldKeys).Should().Be(expected);

    [Theory]
    [InlineData(false, false, "Ok")]
    [InlineData(false, true, "Attention")]
    [InlineData(true, true, "Unavailable")]
    public void Version_box_state_distinguishes_split_and_unreadable_consensus(bool readFault, bool split, string expected) =>
        SystemStatusDecisions.VersionState(readFault, split).Should().Be(expected);

    [Fact]
    public void Version_split_fact_names_versions_and_counts_but_no_replica()
    {
        var split = new HostBuildSplit(
            "The live replicas run different host builds: this one runs 7.3.1, reeve-backend-1 on 7.3.1+22126.",
            Builds: [new HostBuildGroup("7.3.1", 1), new HostBuildGroup("7.3.1+22126", 1)]);

        var fact = SystemStatusDecisions.VersionFact(split, "7.3.1+22126");

        fact.Should().Contain("7.3.1 on 1 replica").And.Contain("7.3.1+22126 on 1 replica").And.Contain("runs 7.3.1+22126");
        fact.Should().NotContain("reeve-backend");
    }

    [Fact]
    public void Version_split_fact_lists_the_larger_group_first_and_names_an_unrecorded_build()
    {
        var split = new HostBuildSplit("technical", Builds: [new HostBuildGroup(null, 1), new HostBuildGroup("7.4.0", 2)]);

        SystemStatusDecisions.VersionFact(split, "7.4.0").Should().Contain("(7.4.0 on 2 replicas, an unrecorded version on 1 replica)");
    }

    [Fact]
    public void Version_read_fault_fact_is_the_description()
    {
        var fault = new HostBuildSplit("The host builds could not be read.", IsReadFault: true);

        SystemStatusDecisions.VersionFact(fault, "7.3.1").Should().Be("The host builds could not be read.");
    }

    [Theory]
    [InlineData("Failed", true)]
    [InlineData("Degraded", true)]
    [InlineData("VersionSkew", true)]
    [InlineData("Suspended", true)]
    [InlineData("Healthy", false)]
    [InlineData("Deploying", false)]
    public void Workload_box_uses_real_workload_states(string state, bool expected) =>
        SystemStatusDecisions.WorkloadNeedsAttention(state).Should().Be(expected);

    [Fact]
    public void A_missing_claim_puts_the_workloads_box_in_attention_and_counts_in_the_headline()
    {
        var state = SystemStatusDecisions.WorkloadsState(workloadsNeedingAttention: 0, volumesAwaitingDecision: 0, missingClaims: 1);
        var box = new SystemStatusBox("workloads", state,
            SystemStatusDecisions.WorkloadsFact(workloads: 2, workloadsNeedingAttention: 0, volumesAwaitingDecision: 0, missingClaims: 1, volumes: 3));

        box.State.Should().Be("Attention");
        box.Fact.Should().Be("1 claim missing · 3 volumes");
        SystemStatusDecisions.StatusLine(NoAlerts, OwnFacts([box], NoHostedAlerts, NoOpenAlerts))
            .Should().Be("1 item needs attention: 1 warning");
    }

    [Fact]
    public void A_workloads_box_with_every_claim_present_reads_ok()
    {
        SystemStatusDecisions.WorkloadsState(0, 0, 0).Should().Be("Ok");
        SystemStatusDecisions.WorkloadsFact(2, 0, 0, 0, 3).Should().Be("2 workloads · 3 volumes");
    }

    [Fact]
    public void A_workload_is_named_by_its_plugin_instance_not_by_its_own_id()
    {
        var workloadId = Guid.NewGuid();
        var pluginId = Guid.NewGuid();

        var identity = SystemStatusDecisions.WorkloadIdentity(workloadId, pluginId, "bridge", new Dictionary<Guid, string> { [pluginId] = "Matter hub" });

        identity.WorkloadInstanceId.Should().Be(workloadId);
        identity.PluginInstanceId.Should().Be(pluginId).And.NotBe(workloadId);
        identity.DisplayName.Should().Be("Matter hub");
    }

    [Fact]
    public void A_workload_whose_plugin_instance_is_gone_is_named_by_its_workload_id()
    {
        var identity = SystemStatusDecisions.WorkloadIdentity(Guid.NewGuid(), Guid.NewGuid(), "bridge", new Dictionary<Guid, string>());

        identity.DisplayName.Should().Be("bridge");
    }

    [Fact]
    public void The_matter_bridge_has_a_gateway_identity_named_for_the_operator_not_by_its_short_id()
    {
        var pluginId = Guid.NewGuid();
        var workload = SystemStatusDecisions.WorkloadIdentity(Guid.NewGuid(), pluginId, "adapter", new Dictionary<Guid, string> { [pluginId] = "Matter / Thread" });

        var identities = SystemStatusDecisions.GatewayIdentities([workload]);

        identities.Should().Contain(workload, "the workload rows are kept");
        var bridge = identities.Single(identity => identity.WorkloadInstanceId == Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeWellKnownIds.MatterBridge);
        bridge.DisplayName.Should().NotBeNullOrWhiteSpace()
            .And.NotBe(bridge.WorkloadInstanceId.ToString()[..8], "a raw short id is what the Gateway box showed before");
        bridge.DisplayName.Should().Be(Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeWellKnownIds.DisplayName);
    }
}
