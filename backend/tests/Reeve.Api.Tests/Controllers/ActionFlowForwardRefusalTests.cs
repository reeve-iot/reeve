using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;

namespace Reeve.Api.Tests.Controllers;

public sealed class ActionFlowForwardRefusalTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");

    public static TheoryData<string> Codes => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(Codes))]
    public async Task An_action_start_the_host_did_not_run_answers_400_with_the_forward_code(string code)
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        var instanceId = Guid.NewGuid();
        orchestrator.StartActionFlowAsync(UserId, instanceId, "pair", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstanceForwardRefusedException(code, "nothing ran"));
        var controller = new PluginActionFlowController(orchestrator, Reeve.Api.Tests.Flows.StartsHere.Instance, Reeve.Api.Tests.Flows.FlowRouters.Plain())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                },
            },
        };

        var result = await controller.Start(instanceId, "pair", CancellationToken.None);

        var problem = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("nothing ran");
        problem.Extensions["errorCode"].Should().Be(code);
    }
}
