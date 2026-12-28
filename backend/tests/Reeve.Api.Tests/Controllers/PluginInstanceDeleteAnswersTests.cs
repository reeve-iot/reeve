using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginInstanceDeleteAnswersTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid InstanceId = Guid.NewGuid();

    private readonly IPluginManagementService service = Substitute.For<IPluginManagementService>();

    [Theory]
    [InlineData("return=representation")]
    [InlineData("respond-async, Return=Representation")]
    public async Task A_caller_that_asks_for_it_is_told_what_became_of_the_release(string prefer)
    {
        var outcome = new PluginInstanceDeleteResponse(PluginInstanceDeleteResponse.TimedOut);
        service.DeleteInstanceAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).Returns(outcome);

        var answer = await Controller().DeleteInstance(InstanceId, prefer, CancellationToken.None);

        answer.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("return=minimal")]
    public async Task Any_other_caller_gets_no_content(string? prefer)
    {
        service.DeleteInstanceAsync(UserId, InstanceId, Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceDeleteResponse(PluginInstanceDeleteResponse.Released));

        (await Controller().DeleteInstance(InstanceId, prefer, CancellationToken.None)).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task A_delete_that_already_runs_answers_409_and_says_what_to_do()
    {
        var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        (await new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance)
            .TryHandleAsync(httpContext, new PluginInstanceDeleteRunningException(InstanceId), CancellationToken.None)).Should().BeTrue();

        httpContext.Response.Body.Position = 0;
        var problem = await JsonSerializer.DeserializeAsync<ProblemDetails>(httpContext.Response.Body, JsonSerializerOptions.Web);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem!.Detail.Should().Contain(InstanceId.ToString()).And.Contain("delete it again");
    }

    [Fact]
    public async Task The_removal_notice_is_answered_as_the_service_gives_it()
    {
        var notice = new PluginInstanceRemovalNoticeResponse("The bridge forgets this pairing.", PluginNotRunning: false);
        service.GetInstanceRemovalNoticeAsync(UserId, InstanceId, Arg.Any<CancellationToken>()).Returns(notice);

        (await NoticeAsync(Controller())).Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(notice);
    }

    [Fact]
    public async Task The_removal_notice_of_an_unknown_instance_answers_404()
    {
        service.GetInstanceRemovalNoticeAsync(default, default, default).ThrowsAsyncForAnyArgs(new PluginInstanceNotFoundException(InstanceId));

        StatusOf(await NoticeAsync(Controller())).Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task The_removal_notice_is_refused_to_a_caller_without_the_permission()
    {
        service.GetInstanceRemovalNoticeAsync(default, default, default).ThrowsAsyncForAnyArgs(new UnauthorizedAccessException("integrations.manage"));

        StatusOf(await NoticeAsync(Controller())).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task The_removal_notice_is_refused_to_a_caller_without_an_identity()
    {
        StatusOf(await NoticeAsync(Controller(new ClaimsIdentity()))).Should().Be(StatusCodes.Status401Unauthorized);
        service.ReceivedCalls().Should().BeEmpty();
    }

    private static async Task<IActionResult?> NoticeAsync(PluginsController controller) =>
        (await controller.GetInstanceRemovalNotice(InstanceId, CancellationToken.None)).Result;

    private static int? StatusOf(IActionResult? answer) => answer.Should().BeAssignableTo<ObjectResult>().Subject.StatusCode;

    private PluginsController Controller(ClaimsIdentity? identity = null) => new(
        pluginManagementService: service,
        auditWriter: Substitute.For<IAuditWriter>(),
        pluginDiagnosticsService: null!,
        pluginViewService: null!,
        diagnosticsViewOptions: Options.Create(new PluginDiagnosticsViewOptions()))
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity ?? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                RequestServices = new ServiceCollection().BuildServiceProvider(),
            },
        },
    };
}
