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
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class ReloadForwardAnswersTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private static readonly Guid InstanceId = Guid.Parse("e5e5e5e5-5555-4555-8555-555555555555");

    [Theory]
    [InlineData("gone")]
    [InlineData("not-host")]
    [InlineData("host_fenced")]
    [InlineData("not-admitted")]
    [InlineData("build_mismatch")]
    [InlineData("forward_not_taken")]
    [InlineData("forward_too_large")]
    public async Task A_reload_that_the_forward_never_delivered_answers_409_with_the_code_of_the_refusal(string code)
    {
        var answer = await ReloadAsync(new PluginInstanceForwardRefusedException(code, "nothing ran"));

        answer.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("nothing ran");
        problem.Extensions["errorCode"].Should().Be(code);
    }

    [Fact]
    public async Task A_reload_the_host_found_not_running_answers_409_without_an_error_code_as_a_local_reload_does()
    {
        var answer = await ReloadAsync(new PluginInstanceNotReloadableException("not running"));

        answer.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("not running");
        problem.Extensions.Should().NotContainKey("errorCode");
    }

    [Fact]
    public async Task A_reload_the_host_refused_with_a_reason_answers_409_with_the_reason_and_no_error_code()
    {
        var answer = await ReloadAsync(new InvalidOperationException("The release needs a newer host."));

        answer.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("The release needs a newer host.");
        problem.Extensions.Should().NotContainKey("errorCode");
    }

    [Fact]
    public async Task A_reload_the_host_refused_for_a_missing_permission_answers_403()
    {
        var answer = await ReloadAsync(new UnauthorizedAccessException("Missing permission"));

        answer.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task A_reload_of_an_instance_the_host_does_not_know_answers_404()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.ReloadInstanceAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(new PluginInstanceNotFoundException(InstanceId));

        var result = await Controller(service).ReloadInstance(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    private static async Task<ObjectResult> ReloadAsync(Exception thrown)
    {
        var service = Substitute.For<IPluginManagementService>();
        service.ReloadInstanceAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(thrown);

        var result = await Controller(service).ReloadInstance(InstanceId, CancellationToken.None);

        return result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
    }

    private static PluginsController Controller(IPluginManagementService service) =>
        new(service, Substitute.For<IAuditWriter>(), null!, null!, Options.Create(new PluginDiagnosticsViewOptions()))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                    RequestServices = new ServiceCollection().BuildServiceProvider(),
                },
            },
        };
}
