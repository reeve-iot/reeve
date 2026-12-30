using AwesomeAssertions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Tests.Alerts;

public sealed class AlertAccessTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlySet<string> Holding(params string[] codes) => new HashSet<string>(codes, StringComparer.Ordinal);

    [Fact]
    public void A_kind_is_viewable_with_its_view_permission_and_never_without_it()
    {
        foreach (var kind in AlertKindCatalog.All.Values)
        {
            AlertAccess.MayView(kind.Code, Holding(kind.ViewPermission)).Should().BeTrue(kind.Code);
            AlertAccess.MayView(kind.Code, Holding()).Should().BeFalse(kind.Code);
            AlertAccess.MayView(kind.Code, Holding(AlertKindCatalog.All.Values.Select(k => k.ViewPermission).Where(p => p != kind.ViewPermission).ToArray()))
                .Should().BeFalse(kind.Code);
        }
    }

    [Fact]
    public void Acting_needs_the_act_permission_even_when_the_viewer_may_see_the_alert()
    {
        var kind = AlertKindCatalog.All["plugin.secret_unreadable"];
        kind.ActPermission.Should().NotBe(kind.ViewPermission, "the case needs a kind whose act permission differs");

        AlertAccess.MayView(kind.Code, Holding(kind.ViewPermission)).Should().BeTrue();
        AlertAccess.MayAct(kind.Code, Holding(kind.ViewPermission)).Should().BeFalse();
        AlertAccess.MayAct(kind.Code, Holding(kind.ViewPermission, kind.ActPermission)).Should().BeTrue();
    }

    [Fact]
    public void Holding_only_the_act_permission_does_not_make_an_alert_visible()
    {
        var kind = AlertKindCatalog.All["plugin.secret_unreadable"];
        AlertAccess.MayView(kind.Code, Holding(kind.ActPermission)).Should().BeFalse();
    }

    [Fact]
    public void An_unknown_kind_is_neither_viewable_nor_actionable()
    {
        var everything = Holding(PermissionCodes.All.ToArray());
        AlertAccess.MayView("not.a.kind", everything).Should().BeFalse();
        AlertAccess.MayAct("not.a.kind", everything).Should().BeFalse();
    }

    [Fact]
    public void Viewable_kinds_are_exactly_those_whose_view_permission_is_held()
    {
        AlertAccess.ViewableKinds(Holding()).Should().BeEmpty();
        var held = Holding(PermissionCodes.EgressView);
        var viewable = AlertAccess.ViewableKinds(held);
        viewable.Should().Contain("egress.denied");
        viewable.Should().NotBeEmpty().And.OnlyContain(code => AlertKindCatalog.All[code].ViewPermission == PermissionCodes.EgressView);
    }

    [Fact]
    public void Every_kind_that_names_a_device_an_automation_a_scene_or_a_workflow_in_its_fingerprint_is_filtered_by_that_subject()
    {
        foreach (var kind in AlertKindCatalog.All.Values)
        {
            if (kind.FingerprintParameters.Contains("deviceId")) kind.SubjectType.Should().Be(AlertSubjectType.Device, kind.Code);
            if (kind.FingerprintParameters.Contains("automationId")) kind.SubjectType.Should().Be(AlertSubjectType.Automation, kind.Code);
            if (kind.FingerprintParameters.Contains("sceneId")) kind.SubjectType.Should().Be(AlertSubjectType.Scene, kind.Code);
            if (kind.FingerprintParameters.Contains("workflowId")) kind.SubjectType.Should().Be(AlertSubjectType.Workflow, kind.Code);
            (kind.SubjectType is null).Should().Be(kind.SubjectAccessParameter is null, kind.Code);
        }
    }

    [Fact]
    public void Every_view_permission_has_a_realtime_group_so_a_push_can_reach_each_audience()
    {
        AlertAccess.RealtimePermissionCodes.Should().Contain(AlertKindCatalog.All.Values.Select(kind => kind.ViewPermission).Distinct());
        AlertAccess.RealtimePermissionCodes.Should().Contain([PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage]);
    }

    [Fact]
    public void A_fix_route_takes_the_alert_parameters_and_escapes_them()
    {
        var kind = AlertKindCatalog.All["plugin.load_fault"];
        var id = Guid.NewGuid();
        AlertRoutes.ResolveFixRoute(kind, new Dictionary<string, string> { ["pluginInstanceId"] = id.ToString("D") })
            .Should().Be($"/app/admin/plugins/{id:D}/diagnostics");
        AlertRoutes.ResolveFixRoute(kind, new Dictionary<string, string> { ["pluginInstanceId"] = "a/b?c" })
            .Should().Be("/app/admin/plugins/a%2Fb%3Fc/diagnostics");
    }

    [Fact]
    public void A_fix_route_is_absent_when_the_kind_has_none_or_a_parameter_it_needs_is_missing()
    {
        AlertRoutes.ResolveFixRoute(AlertKindCatalog.All["tls.certificate_rejected"], new Dictionary<string, string>()).Should().BeNull();
        AlertRoutes.ResolveFixRoute(AlertKindCatalog.All["plugin.load_fault"], new Dictionary<string, string>()).Should().BeNull();
    }

    [Fact]
    public void A_refresh_that_changes_nothing_a_viewer_sees_is_not_a_visible_change()
    {
        var before = Alert();
        AlertRules.VisiblyChanged(before, before with { LastSeenAtUtc = Now.AddMinutes(5) }).Should().BeFalse();
    }

    [Fact]
    public void A_change_to_anything_a_viewer_sees_is_a_visible_change()
    {
        var before = Alert();
        AlertRules.VisiblyChanged(null, before).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { Severity = IssueSeverity.Critical }).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { State = AlertState.Resolved }).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { Active = false }).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { OccurrenceCount = 2 }).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { AttentionEpoch = 2 }).Should().BeTrue();
        AlertRules.VisiblyChanged(before, before with { Payload = before.Payload with { Message = "other" } }).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"replicas":["reeve-0"],"poolId":"garage"}""", """{"poolId": "garage", "replicas": ["reeve-0"]}""", false)]
    [InlineData("""{"replicas":["reeve-0"]}""", """{"replicas": ["reeve-1"]}""", true)]
    [InlineData("""{"replicas":["reeve-0"]}""", null, true)]
    [InlineData(null, """{"replicas":["reeve-0"]}""", true)]
    public void Metadata_is_a_visible_change_only_when_the_document_differs(string? stored, string? raised, bool changed)
    {
        var before = Alert() with { Payload = new AlertPayload("msg", null, null, null, stored) };

        AlertRules.VisiblyChanged(before, before with { Payload = before.Payload with { MetadataJson = raised } }).Should().Be(changed);
    }

    private static AlertRecord Alert() => new(Guid.NewGuid(), "fp", "workload.diagnostic", new Dictionary<string, string>(), null,
        IssueSeverity.Error, AlertLifecycle.Condition, new AlertPayload("msg", null, null, null, null), true, AlertState.Open, 1, 1,
        Now, Now, null, 1, Now, null, null, null, null);
}
