using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Integrations;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class ForwardRefusalAnswersTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private static readonly Guid InstanceId = Guid.Parse("e5e5e5e5-5555-4555-8555-555555555555");

    public static TheoryData<string> Codes => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(Codes))]
    public async Task A_resync_the_host_did_not_run_answers_400_with_the_forward_code(string code)
    {
        var service = Substitute.For<IPluginManagementService>();
        service.TriggerResyncAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceForwardRefusedException(code, "nothing ran"));

        var result = await PluginsController(service).TriggerResync(InstanceId, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("nothing ran");
        problem.Extensions["errorCode"].Should().Be(code);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public async Task A_test_notification_the_host_did_not_run_answers_400_with_the_forward_code(string code)
    {
        var service = Substitute.For<IIntegrationService>();
        var request = new TestNotificationRequest("Title", "Message");
        service.TestNotificationAsync(UserId, InstanceId, request, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceForwardRefusedException(code, "nothing ran"));

        var result = await IntegrationsController(service).TestNotification(InstanceId, request, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("nothing ran");
        problem.Extensions["errorCode"].Should().Be(code);
    }

    private static DefaultHttpContext Context() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
        RequestServices = new ServiceCollection().BuildServiceProvider(),
    };

    private static PluginsController PluginsController(IPluginManagementService service) =>
        new(service, Substitute.For<IAuditWriter>(), null!, null!, Options.Create(new PluginDiagnosticsViewOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = Context() },
        };

    private static IntegrationsController IntegrationsController(IIntegrationService service) =>
        new(service, Substitute.For<IMatterBridgeIntegrationService>())
        {
            ControllerContext = new ControllerContext { HttpContext = Context() },
        };
}
