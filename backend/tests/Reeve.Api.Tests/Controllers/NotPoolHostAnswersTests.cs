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

public sealed class NotPoolHostAnswersTests
{
    private const string Text = "The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).";

    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private static readonly Guid InstanceId = Guid.Parse("e5e5e5e5-5555-4555-8555-555555555555");

    [Fact]
    public async Task A_reload_on_a_replica_that_does_not_host_the_pool_answers_409_with_the_error_code_and_the_host()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.ReloadInstanceAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceNotPoolHostException(Text));

        var result = await PluginsController(service).ReloadInstance(InstanceId, CancellationToken.None);

        var answer = result.Result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(Text);
        problem.Extensions["errorCode"].Should().Be("not_pool_host");
    }

    [Fact]
    public async Task A_resync_on_a_replica_that_does_not_host_the_pool_answers_400_with_the_error_code_and_the_host()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.TriggerResyncAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceNotPoolHostException(Text));

        var result = await PluginsController(service).TriggerResync(InstanceId, CancellationToken.None);

        var answer = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(Text);
        problem.Extensions["errorCode"].Should().Be("not_pool_host");
    }

    [Fact]
    public async Task A_test_notification_on_a_replica_that_does_not_host_the_pool_answers_400_with_the_error_code_and_the_host()
    {
        var service = Substitute.For<IIntegrationService>();
        var request = new TestNotificationRequest("Title", "Message");
        service.TestNotificationAsync(UserId, InstanceId, request, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceNotPoolHostException(Text));

        var result = await IntegrationsController(service).TestNotification(InstanceId, request, CancellationToken.None);

        var answer = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(Text);
        problem.Extensions["errorCode"].Should().Be("not_pool_host");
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
