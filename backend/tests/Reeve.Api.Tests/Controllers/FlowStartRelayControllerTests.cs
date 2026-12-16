using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Flows;
using Reeve.Api.Tests.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class FlowStartRelayControllerTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private const string Pool = "garage";
    private static readonly TimeSpan CatchUp = TimeSpan.FromSeconds(20);
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly IOwnerRouter owners = Substitute.For<IOwnerRouter>();
    private readonly PlacesAt placement = new(new FlowStartPlacement.PoolHost(Pool));
    private readonly IConfigFlowOrchestrator configFlows = Substitute.For<IConfigFlowOrchestrator>();
    private string? kind;
    private OwnerKey? key;
    private TimeSpan answerBudget;

    public FlowStartRelayControllerTests()
    {
        owners.AskOwnerAsync(Arg.Do<OwnerKey>(k => key = k), Arg.Do<string>(k => kind = k), Arg.Any<string>(), Arg.Do<OwnerBudget>(b => answerBudget = b.Answer), Arg.Any<CancellationToken>())
            .Returns(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer));
    }

    [Fact]
    public async Task A_configuration_start_asks_for_the_placement_of_the_type_and_relays_it_with_the_catch_up_wait()
    {
        var result = await Context(new PluginConfigFlowController(configFlows, Router(), placement, Resolver()))
            .Start(new ConfigFlowStartRequest("pool-fixture"), CancellationToken.None);

        Relayed(result.Result!, FlowSubmitRouter.ConfigFlowStart, nameof(IFlowStartPlacement.ForTypeAsync), FlowSubmitRouter.TypeStartWait(CatchUp), FlowSubmitRouter.StartNoAnswerText);
    }

    [Fact]
    public async Task An_options_start_asks_for_the_placement_of_the_type_of_the_instance_and_relays_it_with_the_catch_up_wait()
    {
        var result = await Context(new PluginOptionsFlowController(configFlows, Router(), placement, Resolver()))
            .Start(Guid.NewGuid(), CancellationToken.None);

        Relayed(result.Result!, FlowSubmitRouter.ConfigFlowStart, nameof(IFlowStartPlacement.ForInstanceTypeAsync), FlowSubmitRouter.TypeStartWait(CatchUp), FlowSubmitRouter.StartNoAnswerText);
    }

    [Fact]
    public async Task An_action_start_asks_for_the_placement_of_the_running_instance_and_relays_it_with_the_pool_call_wait()
    {
        var result = await Context(new PluginActionFlowController(configFlows, placement, Router()))
            .Start(Guid.NewGuid(), "pair", CancellationToken.None);

        Relayed(result.Result!, FlowSubmitRouter.ConfigFlowStart, nameof(IFlowStartPlacement.ForRunningInstanceAsync), FlowSubmitRouter.PooledStartWait, FlowSubmitRouter.StartNoAnswerText);
    }

    [Fact]
    public async Task A_repair_start_asks_for_the_placement_of_the_alert_after_the_may_act_check_and_relays_it_with_the_repair_text()
    {
        var alertId = Guid.NewGuid();
        var alerts = Substitute.For<IAlertQuery>();
        alerts.GetAsync(Arg.Any<AlertViewer>(), alertId, Arg.Any<CancellationToken>()).Returns(new AlertListItem(
            new AlertRecord(alertId, "fp", "plugin.issue", new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
                new AlertPayload("msg", null, null, "flow", null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
            true, false, []));

        var result = await Context(new AlertRepairFlowsController(alerts, Substitute.For<IRepairFlowOrchestrator>(), Router(), placement))
            .StartRepairFlow(alertId, CancellationToken.None);

        Relayed(result, FlowSubmitRouter.RepairFlowStart, nameof(IFlowStartPlacement.ForRepairAsync), FlowSubmitRouter.PooledStartWait, FlowSubmitRouter.RepairStartNoAnswerText);
    }

    private void Relayed(IActionResult result, string expectedKind, string expectedPlacement, TimeSpan expectedWait, string expectedText)
    {
        placement.Asked.Should().Equal(expectedPlacement);
        kind.Should().Be(expectedKind);
        key.Should().Be(PoolHostKey.Of(Pool));
        answerBudget.Should().Be(expectedWait + FlowSubmitRouter.ForwardingSlack);
        var problem = result.Should().BeAssignableTo<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(expectedText);
    }

    private FlowSubmitRouter Router() =>
        new(relay, owners, new ReplicaEligibility(), Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);

    private static IInstalledPluginTypeResolver Resolver()
    {
        var resolver = Substitute.For<IInstalledPluginTypeResolver>();
        resolver.CatchUpTimeout.Returns(CatchUp);
        return resolver;
    }

    private static T Context<T>(T controller) where T : ControllerBase
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, UserId.ToString()),
            new(AuthenticationConstants.PermissionsClaim, PermissionCodes.IntegrationsManage),
        };
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) },
        };
        return controller;
    }
}
