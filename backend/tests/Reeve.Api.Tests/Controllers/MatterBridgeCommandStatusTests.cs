using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class MatterBridgeCommandStatusTests
{
    private static readonly Guid UserId = Guid.Parse("7b7b7b7b-7777-4777-8777-777777777777");
    private const int FabricIndex = 3;

    [Fact]
    public async Task A_command_the_holder_did_not_take_answers_503_and_says_a_retry_is_safe()
    {
        var service = Substitute.For<IMatterBridgeIntegrationService>();
        var call = CommandFor(service, "remove",
            new MatterBridgeLinkBusyException("The replica holding the Matter bridge link did not take the command."));
        var controller = WithUser(new IntegrationsController(Substitute.For<IIntegrationService>(), service));

        var answer = await AnswerAsync(controller, () => call(controller));

        answer.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        answer.Problem.Extensions["errorCode"].Should().Be(MatterBridgeErrorCodes.LinkBusy);
        answer.RetryAfter.Should().Be("1", "nothing ran, so the caller may repeat the command after a short wait");
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("open")]
    [InlineData("rotate")]
    public async Task A_command_the_bridge_did_not_confirm_answers_504(string action)
    {
        var service = Substitute.For<IMatterBridgeIntegrationService>();
        var call = CommandFor(service, action,
            new MatterBridgeCommandUnconfirmedException("The Matter bridge did not report the result in time."));
        var controller = WithUser(new IntegrationsController(Substitute.For<IIntegrationService>(), service));

        var answer = await AnswerAsync(controller, () => call(controller));

        answer.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        answer.Problem.Extensions["errorCode"].Should().Be(MatterBridgeErrorCodes.Unconfirmed);
        answer.RetryAfter.Should().BeEmpty(
            "the command may still have been applied, so nothing may tell the caller to repeat it");
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("open")]
    [InlineData("rotate")]
    public async Task A_command_refused_without_a_live_link_still_answers_400(string action)
    {
        var service = Substitute.For<IMatterBridgeIntegrationService>();
        var call = CommandFor(service, action,
            new IntegrationConfigurationException("The Matter bridge is not connected."));
        var controller = WithUser(new IntegrationsController(Substitute.For<IIntegrationService>(), service));

        var answer = await AnswerAsync(controller, () => call(controller));

        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Problem.Extensions.Should().NotContainKey("errorCode", "an unconnected bridge is not a code the SPA acts on");
    }

    [Fact]
    public async Task Exporting_an_unknown_scene_answers_404()
    {
        var sceneId = Guid.NewGuid();
        var service = Substitute.For<IMatterBridgeIntegrationService>();
        service.SetSceneExposureAsync(Arg.Any<Guid>(), sceneId, Arg.Any<UpdateMatterBridgeSceneExposureRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new Reeve.Application.Scenes.SceneNotFoundException(sceneId));
        var controller = WithUser(new IntegrationsController(Substitute.For<IIntegrationService>(), service));

        var answer = await AnswerAsync(controller, () => StatusOf(
            controller.UpdateMatterBridgeSceneExposure(sceneId, new UpdateMatterBridgeSceneExposureRequest(true), CancellationToken.None)));

        answer.Status.Should().Be(StatusCodes.Status404NotFound);
    }

    private static Func<IntegrationsController, Task<IActionResult>> CommandFor(
        IMatterBridgeIntegrationService service, string action, Exception failure)
    {
        switch (action)
        {
            case "remove":
                service.RemoveFabricAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                    .ThrowsAsyncForAnyArgs(failure);
                return controller => controller.RemoveMatterBridgeFabric(FabricIndex, CancellationToken.None);
            case "open":
                service.OpenCommissioningWindowAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .ThrowsAsyncForAnyArgs(failure);
                return controller => StatusOf(controller.OpenMatterBridgeCommissioning(null, CancellationToken.None));
            default:
                service.RotatePairingCodeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .ThrowsAsyncForAnyArgs(failure);
                return controller => StatusOf(controller.RotateMatterBridgeCode(CancellationToken.None));
        }
    }

    private static async Task<IActionResult> StatusOf<T>(Task<ActionResult<T>> action) =>
        ((IConvertToActionResult)await action).Convert();

    private static async Task<Answer> AnswerAsync(ControllerBase controller, Func<Task<IActionResult>> action)
    {
        var objectResult = (await action()).Should().BeAssignableTo<ObjectResult>().Subject;
        return new Answer(
            objectResult.StatusCode ?? 0,
            objectResult.Value.Should().BeOfType<ProblemDetails>().Subject,
            controller.Response.Headers.RetryAfter.ToString());
    }

    private sealed record Answer(int Status, ProblemDetails Problem, string RetryAfter);

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                RequestServices = new ServiceCollection().BuildServiceProvider(),
            },
        };
        return controller;
    }
}
