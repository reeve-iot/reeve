using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Api.Tests.Controllers;

public sealed class AlertsControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.Parse("99999999-0000-0000-0000-000000000001");
    private static readonly Guid AlertId = Guid.Parse("11111111-0000-0000-0000-000000000001");

    private readonly IAlertQuery query = Substitute.For<IAlertQuery>();
    private readonly IAlertRegistry registry = Substitute.For<IAlertRegistry>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();

    private AlertsController Controller(params string[] permissions)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        registry.AcknowledgeAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        registry.SnoozeAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(true);
        registry.SilenceAsync(default!, default, default, default, default).ReturnsForAnyArgs(true);
        registry.RemoveSuppressionAsync(default!, default, default, default).ReturnsForAnyArgs(false);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId.ToString()) };
        claims.AddRange(permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)));
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused").Options);
        return new AlertsController(query, new AlertActionService(query, registry, audit, clock), db,
            Substitute.For<IRuntimeSettingsStore>(), plugins, audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                    RequestServices = new ServiceCollection().BuildServiceProvider()
                }
            }
        };
    }

    private static AlertListItem Item(string kind, bool attention = true) => new(
        new AlertRecord(AlertId, "fp", kind, new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
            new AlertPayload("msg", null, null, null, null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
        attention, false, []);

    [Fact]
    public async Task Delivery_settings_require_home_manage()
    {
        var response = await Controller(PermissionCodes.DevicesManage).GetDelivery(CancellationToken.None);

        response.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Delivery_put_rejects_invalid_severity_duplicate_sinks_and_more_than_twenty_sinks()
    {
        var controller = Controller(PermissionCodes.HomeManage);

        (await controller.PutDelivery(new AlertDeliverySettingsDto("Info", []), CancellationToken.None)).Result
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.PutDelivery(new AlertDeliverySettingsDto("Error", [AlertId, AlertId]), CancellationToken.None)).Result
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.PutDelivery(new AlertDeliverySettingsDto("Error", Enumerable.Range(1, 21).Select(_ => Guid.NewGuid()).ToArray()), CancellationToken.None)).Result
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Listing_asks_the_store_as_the_caller_with_the_permissions_of_the_callers_claims()
    {
        query.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>()).Returns(new AlertPage([Item("egress.denied")], 7, 3, 2));

        var result = await Controller(PermissionCodes.EgressView).List(null, "egress.denied", null, null, null, null, null, null, null, CancellationToken.None);

        var response = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AlertListResponse>().Subject;
        (response.Total, response.AttentionCount, response.CriticalCount, response.Items.Count).Should().Be((7, 3, 2, 1));
        await query.Received(1).ListAsync(
            Arg.Is<AlertViewer>(viewer => viewer.UserId == UserId && viewer.PermissionCodes.SetEquals(new[] { PermissionCodes.EgressView })),
            Arg.Is<AlertListQuery>(q => q.Kind == "egress.denied" && q.Limit == 100), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_listed_alert_tells_the_caller_whether_they_may_act_on_it()
    {
        query.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>())
            .Returns(new AlertPage([Item("plugin.secret_unreadable")], 1, 1, 0));

        var viewOnly = await Controller(PermissionCodes.IntegrationsManage).List(null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var withAct = await Controller(PermissionCodes.IntegrationsManage, PermissionCodes.SecretsBind).List(null, null, null, null, null, null, null, null, null, CancellationToken.None);

        ((AlertListResponse)((OkObjectResult)viewOnly.Result!).Value!).Items.Single().CanAct.Should().BeFalse();
        ((AlertListResponse)((OkObjectResult)withAct.Result!).Value!).Items.Single().CanAct.Should().BeTrue();
    }

    [Fact]
    public async Task An_alert_of_a_supervised_instance_offers_no_repair_flow_and_one_of_another_instance_keeps_its_offer()
    {
        var supervised = Guid.NewGuid();
        var other = Guid.NewGuid();
        plugins.IsSupervised(supervised).Returns(true);
        query.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>())
            .Returns(new AlertPage([Repairable(supervised), Repairable(other)], 2, 2, 0));

        var result = await Controller(PermissionCodes.IntegrationsManage).List(null, null, null, null, null, null, null, null, null, CancellationToken.None);

        ((AlertListResponse)((OkObjectResult)result.Result!).Value!).Items.Select(item => (item.PluginInstanceId, item.RepairFlowId))
            .Should().Equal((supervised, null), (other, "reauth"));
    }

    private static AlertListItem Repairable(Guid instanceId) => new(
        new AlertRecord(Guid.NewGuid(), "fp", "plugin.secret_unreadable", new Dictionary<string, string>(), instanceId, IssueSeverity.Error, AlertLifecycle.Condition,
            new AlertPayload("msg", null, "reauth", null, null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
        true, false, []);

    [Fact]
    public async Task A_subject_id_without_a_subject_type_and_an_out_of_range_page_are_rejected_before_the_store_is_asked()
    {
        var controller = Controller(PermissionCodes.DevicesManage);

        (await controller.List(null, null, null, null, null, null, null, Guid.NewGuid(), null, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, limit: 0)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, limit: 501)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, offset: -1)).Result.Should().BeOfType<BadRequestObjectResult>();

        query.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_severity_ceiling_and_the_suppression_mode_reach_the_store_and_leave_the_other_filters_alone()
    {
        query.ListAsync(Arg.Any<AlertViewer>(), Arg.Any<AlertListQuery>(), Arg.Any<CancellationToken>()).Returns(new AlertPage([], 0, 0, 0));
        var controller = Controller(PermissionCodes.DevicesManage);

        await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, maxSeverity: IssueSeverity.Info, suppression: AlertSuppressionMode.Snoozed);
        await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None);
        await controller.List(null, null, IssueSeverity.Warning, null, null, null, null, null, null, CancellationToken.None, maxSeverity: IssueSeverity.Warning);

        await query.Received(1).ListAsync(Arg.Any<AlertViewer>(),
            Arg.Is<AlertListQuery>(q => q.MaximumSeverity == IssueSeverity.Info && q.SuppressedBy == AlertSuppressionMode.Snoozed), Arg.Any<CancellationToken>());
        await query.Received(1).ListAsync(Arg.Any<AlertViewer>(),
            Arg.Is<AlertListQuery>(q => q.MinimumSeverity == IssueSeverity.Warning && q.MaximumSeverity == IssueSeverity.Warning), Arg.Any<CancellationToken>());
        await query.Received(1).ListAsync(Arg.Any<AlertViewer>(),
            Arg.Is<AlertListQuery>(q => q.MaximumSeverity == null && q.SuppressedBy == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_box_id_no_status_box_has_is_rejected_before_the_store_is_asked_and_a_known_one_is_passed_on()
    {
        var controller = Controller(PermissionCodes.DevicesManage);
        query.ListAsync(default!, default!, default).ReturnsForAnyArgs(new AlertPage([], 0, 0, 0));

        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, boxId: "unknown")).Result.Should().BeOfType<BadRequestObjectResult>();
        query.ReceivedCalls().Should().BeEmpty();

        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, boxId: "devices")).Result.Should().BeOfType<OkObjectResult>();
        await query.Received(1).ListAsync(Arg.Any<AlertViewer>(), Arg.Is<AlertListQuery>(q => q.BoxId == "devices"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unknown_severity_ceiling_or_suppression_mode_and_a_ceiling_below_the_floor_are_rejected_before_the_store_is_asked()
    {
        var controller = Controller(PermissionCodes.DevicesManage);

        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, maxSeverity: (IssueSeverity)99)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await controller.List(null, null, null, null, null, null, null, null, null, CancellationToken.None, suppression: (AlertSuppressionMode)99)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await controller.List(null, null, IssueSeverity.Error, null, null, null, null, null, null, CancellationToken.None, maxSeverity: IssueSeverity.Warning)).Result.Should().BeOfType<BadRequestObjectResult>();

        query.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Acting_on_an_alert_the_caller_cannot_see_is_a_404_and_changes_nothing()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns((AlertListItem?)null);

        (await Controller(PermissionCodes.DevicesManage).Acknowledge(AlertId, CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();

        registry.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Acting_without_the_act_permission_is_a_403_and_changes_nothing()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns(Item("plugin.secret_unreadable"));
        var controller = Controller(PermissionCodes.IntegrationsManage);

        (await controller.Acknowledge(AlertId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.Snooze(AlertId, new AlertSnoozeRequest("1d"), CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.Silence(AlertId, null, CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.Unsnooze(AlertId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.Unsilence(AlertId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);

        registry.ReceivedCalls().Should().BeEmpty();
        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Acknowledging_with_the_act_permission_returns_the_alert_as_the_caller_now_sees_it()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns(Item("egress.denied", attention: false));

        var result = await Controller(PermissionCodes.EgressView, PermissionCodes.EgressManage).Acknowledge(AlertId, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AlertDto>().Which.NeedsAttention.Should().BeFalse();
        await registry.Received(1).AcknowledgeAsync("fp", UserId, Now, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("2h")]
    [InlineData("")]
    [InlineData("1D")]
    public async Task A_snooze_duration_other_than_the_three_offered_is_rejected(string duration)
    {
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns(Item("egress.denied"));

        var result = await Controller(PermissionCodes.EgressView, PermissionCodes.EgressManage).Snooze(AlertId, new AlertSnoozeRequest(duration), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        registry.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Reversing_a_snooze_that_is_not_set_is_a_409()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns(Item("egress.denied"));

        (await Controller(PermissionCodes.EgressView, PermissionCodes.EgressManage).Unsnooze(AlertId, CancellationToken.None))
            .Should().BeOfType<ConflictObjectResult>();
    }
}
