using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginActionFlowControllerTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");

    [Fact]
    public void Start_requires_the_integrations_manage_policy()
    {
        var policy = typeof(PluginActionFlowController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();
        policy.Should().Contain(AuthorizationPolicies.IntegrationsManage);
    }

    [Fact]
    public async Task Start_delegates_to_orchestrator_and_returns_start_response()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var instanceId = Guid.NewGuid();
        var step = ConfigFlowStep.Form("a-step1", "Enter code", []);
        orchestrator.StartActionFlowAsync(UserId, instanceId, "commission", Arg.Any<CancellationToken>())
            .Returns(("flow-123", step));

        var controller = CreateController(orchestrator, WithUser(UserId));

        var result = await controller.Start(instanceId, "commission", CancellationToken.None);

        await orchestrator.Received(1).StartActionFlowAsync(UserId, instanceId, "commission", Arg.Any<CancellationToken>());
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<ConfigFlowStartResponse>().Subject;
        body.FlowId.Should().Be("flow-123");
        body.Step.Id.Should().Be("a-step1");
    }

    [Fact]
    public async Task Start_passes_a_client_value_steps_kind_and_hints_to_the_client()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var instanceId = Guid.NewGuid();
        var step = ConfigFlowStep.ClientValue("a-cv", "Phone network", "test.kind",
            new Dictionary<string, string> { ["network"] = "Home" });
        orchestrator.StartActionFlowAsync(UserId, instanceId, "phone", Arg.Any<CancellationToken>())
            .Returns(("flow-1", step));
        var controller = CreateController(orchestrator, WithUser(UserId));

        var result = await controller.Start(instanceId, "phone", CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ConfigFlowStartResponse>().Subject;
        body.Step.Mode.Should().Be(nameof(ConfigFlowStepMode.ClientValue));
        body.Step.ClientValueKind.Should().Be("test.kind");
        body.Step.ClientValueHints.Should().BeEquivalentTo(new Dictionary<string, string> { ["network"] = "Home" });
    }

    [Fact]
    public async Task Start_returns_404_when_instance_not_found()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var instanceId = Guid.NewGuid();
        orchestrator.StartActionFlowAsync(UserId, instanceId, "commission", Arg.Any<CancellationToken>())
            .Returns<Task<(string, ConfigFlowStep)>>(_ => throw new PluginInstanceNotFoundException(instanceId));

        var controller = CreateController(orchestrator, WithUser(UserId));

        var result = await controller.Start(instanceId, "commission", CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Start_returns_400_when_action_invalid()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var instanceId = Guid.NewGuid();
        orchestrator.StartActionFlowAsync(UserId, instanceId, "nope", Arg.Any<CancellationToken>())
            .Returns<Task<(string, ConfigFlowStep)>>(_ => throw new ArgumentException("no such action"));

        var controller = CreateController(orchestrator, WithUser(UserId));

        var result = await controller.Start(instanceId, "nope", CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Start_returns_401_when_no_user_id_claim()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var controller = CreateController(orchestrator, new ClaimsPrincipal(new ClaimsIdentity()));

        var result = await controller.Start(Guid.NewGuid(), "commission", CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedObjectResult>();
        await orchestrator.DidNotReceive().StartActionFlowAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static PluginActionFlowController CreateController(IConfigFlowOrchestrator orchestrator, ClaimsPrincipal user) =>
        new(orchestrator, Flows.StartsHere.Instance, Flows.FlowRouters.Plain())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user },
            },
        };

    private static ClaimsPrincipal WithUser(Guid userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test"));
}
