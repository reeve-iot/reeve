using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Tests.Controllers;

public sealed class AlertRepairFlowsControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.Parse("99999999-0000-0000-0000-000000000001");
    private static readonly Guid FlowAlertId = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid OtherAlertId = Guid.Parse("11111111-0000-0000-0000-000000000002");
    private const string FlowId = "flow-1";

    private readonly IAlertQuery query = Substitute.For<IAlertQuery>();
    private readonly IRepairFlowOrchestrator orchestrator = Substitute.For<IRepairFlowOrchestrator>();

    public AlertRepairFlowsControllerTests()
    {
        orchestrator.GetIssueIdAsync(UserId, FlowId, Arg.Any<CancellationToken>()).Returns(FlowAlertId);
        query.GetAsync(Arg.Any<AlertViewer>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Item(call.ArgAt<Guid>(1), "plugin.issue"));
    }

    private AlertRepairFlowsController Controller(params string[] permissions)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId.ToString()) };
        claims.AddRange(permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)));
        return new AlertRepairFlowsController(query, orchestrator)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                    RequestServices = new ServiceCollection().BuildServiceProvider(),
                },
            },
        };
    }

    private static AlertListItem Item(Guid id, string kind) => new(
        new AlertRecord(id, "fp", kind, new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
            new AlertPayload("msg", null, null, "flow", null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
        true, false, []);

    private static RepairFlowSubmitRequest Submission() =>
        new("step", new Dictionary<string, object?>());

    [Fact]
    public async Task Submitting_without_the_act_permission_of_the_alerts_kind_is_refused_and_reaches_no_flow()
    {
        var result = await Controller(PermissionCodes.SecretsBind).SubmitRepairFlow(FlowAlertId, FlowId, Submission(), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await orchestrator.DidNotReceiveWithAnyArgs().SubmitAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task Aborting_without_the_act_permission_of_the_alerts_kind_is_refused_and_keeps_the_flow()
    {
        var result = await Controller(PermissionCodes.SecretsBind).AbortRepairFlow(FlowAlertId, FlowId, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await orchestrator.DidNotReceiveWithAnyArgs().AbortAsync(default, default!, default);
    }

    [Fact]
    public async Task A_route_naming_another_alert_the_caller_may_act_on_does_not_reach_the_flow()
    {
        var controller = Controller(PermissionCodes.IntegrationsManage);

        var submit = await controller.SubmitRepairFlow(OtherAlertId, FlowId, Submission(), CancellationToken.None);
        var abort = await controller.AbortRepairFlow(OtherAlertId, FlowId, CancellationToken.None);

        submit.Should().BeOfType<NotFoundObjectResult>();
        abort.Should().BeOfType<NotFoundObjectResult>();
        await orchestrator.DidNotReceiveWithAnyArgs().SubmitAsync(default, default!, default!, default!, default);
        await orchestrator.DidNotReceiveWithAnyArgs().AbortAsync(default, default!, default);
    }

    [Fact]
    public async Task The_flows_own_alert_is_what_the_permission_is_judged_on()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), OtherAlertId, Arg.Any<CancellationToken>()).Returns(Item(OtherAlertId, "plugin.issue"));
        query.GetAsync(Arg.Any<AlertViewer>(), FlowAlertId, Arg.Any<CancellationToken>()).Returns(Item(FlowAlertId, "plugin.secret_unreadable"));

        var result = await Controller(PermissionCodes.IntegrationsManage)
            .AbortRepairFlow(FlowAlertId, FlowId, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await orchestrator.DidNotReceiveWithAnyArgs().AbortAsync(default, default!, default);
    }

    [Fact]
    public async Task A_purged_alert_leaves_the_flow_gone_for_submit_and_abort()
    {
        query.GetAsync(Arg.Any<AlertViewer>(), FlowAlertId, Arg.Any<CancellationToken>()).Returns((AlertListItem?)null);
        var controller = Controller(PermissionCodes.IntegrationsManage);

        var submit = await controller.SubmitRepairFlow(FlowAlertId, FlowId, Submission(), CancellationToken.None);
        var abort = await controller.AbortRepairFlow(FlowAlertId, FlowId, CancellationToken.None);

        submit.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
        abort.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
    }

    [Fact]
    public async Task A_flow_that_has_expired_is_gone_and_one_owned_by_another_user_is_not_found()
    {
        orchestrator.GetIssueIdAsync(UserId, "expired", Arg.Any<CancellationToken>()).ThrowsAsync(new RepairFlowNotFoundException("expired"));
        orchestrator.GetIssueIdAsync(UserId, "foreign", Arg.Any<CancellationToken>()).ThrowsAsync(new RepairFlowAccessDeniedException("foreign"));
        var controller = Controller(PermissionCodes.IntegrationsManage);

        (await controller.AbortRepairFlow(FlowAlertId, "expired", CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
        (await controller.AbortRepairFlow(FlowAlertId, "foreign", CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();
        (await controller.SubmitRepairFlow(FlowAlertId, "expired", Submission(), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
        (await controller.SubmitRepairFlow(FlowAlertId, "foreign", Submission(), CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task A_second_submit_while_the_step_runs_is_a_conflict_and_a_flow_that_ended_meanwhile_is_gone()
    {
        orchestrator.SubmitAsync(UserId, FlowId, "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<RepairFlowSubmitResult>(_ => throw new RepairFlowBusyException(FlowId), _ => throw new RepairFlowNotFoundException(FlowId));
        var controller = Controller(PermissionCodes.IntegrationsManage);

        var busy = await controller.SubmitRepairFlow(FlowAlertId, FlowId, Submission(), CancellationToken.None);
        var gone = await controller.SubmitRepairFlow(FlowAlertId, FlowId, Submission(), CancellationToken.None);

        busy.Should().BeOfType<ConflictObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("This step is already running.");
        gone.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
    }

    [Fact]
    public async Task Starting_a_repair_flow_answers_with_the_first_step_the_flow_shows()
    {
        orchestrator.StartAsync(UserId, FlowAlertId, Arg.Any<CancellationToken>())
            .Returns(new RepairFlowStartResult(FlowId, ConfigFlowStep.Form("confirm", "Confirm the repair", [])));

        var result = await AlertRepairFlowsController.StartRepairFlowHereAsync(orchestrator, UserId, FlowAlertId, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<RepairFlowStartResponse>().Subject;
        body.FlowId.Should().Be(FlowId);
        body.Step.Id.Should().Be("confirm");
        body.Step.Title.Should().Be("Confirm the repair");
        body.Step.Mode.Should().Be(nameof(ConfigFlowStepMode.Form));
    }

    [Fact]
    public async Task A_caller_who_may_act_on_the_flows_alert_aborts_it()
    {
        var result = await Controller(PermissionCodes.IntegrationsManage).AbortRepairFlow(FlowAlertId, FlowId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await orchestrator.Received(1).AbortAsync(UserId, FlowId, Arg.Any<CancellationToken>());
    }
}
