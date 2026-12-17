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

public sealed class PluginPoolOperationAnswersTests
{
    private static readonly Guid UserId = Guid.Parse("d5d5d5d5-5555-4555-8555-555555555555");
    private static readonly Guid InstanceId = Guid.NewGuid();

    public static TheoryData<Exception, int, string> Failures => new()
    {
        { new PluginOperationUnconfirmedException("The pool did not answer; the supervisor carries on."), StatusCodes.Status504GatewayTimeout, "plugin_operation_unconfirmed" },
        { new PluginPoolUnreachableException("The pool is not connected to this replica."), StatusCodes.Status503ServiceUnavailable, "plugin_pool_unreachable" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Disabling_an_instance_through_the_update_route_answers_what_the_stop_answered(Exception failure, int status, string code)
    {
        var service = Substitute.For<IPluginManagementService>();
        service.UpdateInstanceAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<UpdatePluginInstanceRequest>(), Arg.Any<CancellationToken>()).ThrowsAsyncForAnyArgs(failure);
        var controller = WithUser(new PluginsController(service, Substitute.For<IAuditWriter>(), null!, null!, Options.Create(new PluginDiagnosticsViewOptions())));

        var (answered, problem) = await AnswerAsync(() => controller.UpdateInstance(InstanceId, new UpdatePluginInstanceRequest("Name", false, new Dictionary<string, string>()), CancellationToken.None));

        answered.Should().Be(status);
        problem.Status.Should().Be(status);
        problem.Detail.Should().Be(failure.Message);
        problem.Extensions["errorCode"].As<JsonElement>().GetString().Should().Be(code);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Enabling_and_reloading_answer_the_same_through_the_one_mapping(Exception failure, int status, string code)
    {
        var service = Substitute.For<IPluginManagementService>();
        service.SetEnabledAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).ThrowsAsyncForAnyArgs(failure);
        service.ReloadInstanceAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsyncForAnyArgs(failure);
        var controller = WithUser(new PluginsController(service, Substitute.For<IAuditWriter>(), null!, null!, Options.Create(new PluginDiagnosticsViewOptions())));

        var (enabled, enabledProblem) = await AnswerAsync(() => controller.SetEnabled(InstanceId, new SetPluginInstanceEnabledRequest(false), CancellationToken.None));
        var (reloaded, reloadedProblem) = await AnswerAsync(() => controller.ReloadInstance(InstanceId, CancellationToken.None));

        (enabled, reloaded).Should().Be((status, status));
        enabledProblem.Extensions["errorCode"].As<JsonElement>().GetString().Should().Be(code);
        reloadedProblem.Extensions["errorCode"].As<JsonElement>().GetString().Should().Be(code);
    }

    private static async Task<(int Status, ProblemDetails Problem)> AnswerAsync<T>(Func<Task<T>> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("The action was expected to throw into the exception handler.");
        }
        catch (Exception exception) when (exception is PluginOperationUnconfirmedException or PluginPoolUnreachableException)
        {
            var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
            var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
            (await handler.TryHandleAsync(httpContext, exception, CancellationToken.None)).Should().BeTrue();

            httpContext.Response.Body.Position = 0;
            var problem = await JsonSerializer.DeserializeAsync<ProblemDetails>(
                httpContext.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return (httpContext.Response.StatusCode, problem.Should().NotBeNull().And.Subject.As<ProblemDetails>());
        }
    }

    private static PluginsController WithUser(PluginsController controller)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                RequestServices = new ServiceCollection().BuildServiceProvider(),
            },
        };
        return controller;
    }
}
