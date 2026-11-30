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

public sealed class PluginsControllerUninstallConflictTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");

    [Fact]
    public async Task Uninstalling_a_type_with_instances_answers_409_naming_them()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.UninstallTypeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginTypeHasInstancesException(
                "acme-agent", ["Kitchen agent", "Hall agent"]));

        var (status, problem) = await UninstallAsync(service);

        status.Should().Be(StatusCodes.Status409Conflict);
        problem.Status.Should().Be(StatusCodes.Status409Conflict, "the body's status must agree with the response line");

        Reason(problem).Should().Be("instances_exist",
            "the dialog branches on this code; without it the refusal is an error the operator can only dismiss");
        Instances(problem).Should().Equal(["Kitchen agent", "Hall agent"],
            "the operator has to be told WHICH instances block the uninstall, by their display names");
    }

    [Fact]
    public async Task A_caller_that_prefers_a_representation_gets_the_runs_that_kept_the_blocks()
    {
        var service = Substitute.For<IPluginManagementService>();
        var outcome = new PluginUninstallResponse("kept", [new PluginUninstallLiveRunResponse(Guid.NewGuid(), Guid.NewGuid(), "Morning", "Running")]);
        service.UninstallTypeAsync(Arg.Any<Guid>(), "acme-agent", Arg.Any<CancellationToken>()).Returns(outcome);
        var controller = CreateController(service);
        controller.Request.Headers["Prefer"] = "respond-async, return=representation";

        var result = await controller.UninstallType("acme-agent", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(outcome);
    }

    [Fact]
    public async Task A_caller_that_states_no_preference_gets_204_as_an_older_frontend_expects()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.UninstallTypeAsync(Arg.Any<Guid>(), "acme-agent", Arg.Any<CancellationToken>())
            .Returns(new PluginUninstallResponse("kept", [new PluginUninstallLiveRunResponse(Guid.NewGuid(), Guid.NewGuid(), "Morning", "Running")]));

        var result = await CreateController(service).UninstallType("acme-agent", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>("an older frontend parses the success as an empty body");
    }

    [Fact]
    public async Task A_start_refused_because_its_plugin_was_uninstalled_answers_409()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var refused = new ReeveWorkflow.Core.Execution.WorkflowStartRefusedException(
            Guid.NewGuid(), NativeBlockRetirements.RefusedStartCode, "Workflow uses a block of plugin 'acme-agent'.");

        (await handler.TryHandleAsync(httpContext, refused, CancellationToken.None)).Should().BeTrue();

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict,
            "the workflow is not forbidden to the caller; it conflicts with the plugin's uninstall");
    }

    private static async Task<(int Status, ProblemDetails Problem)> UninstallAsync(IPluginManagementService service)
    {
        try
        {
            var result = await CreateController(service).UninstallType("acme-agent", CancellationToken.None);
            var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
            return (objectResult.StatusCode ?? 0, objectResult.Value.Should().BeOfType<ProblemDetails>().Subject);
        }
        catch (Exception exception)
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

    private static string? Reason(ProblemDetails problem) =>
        !problem.Extensions.TryGetValue("reason", out var value) ? null
        : value is JsonElement element ? element.GetString()
        : value as string;

    private static IReadOnlyList<string> Instances(ProblemDetails problem) =>
        !problem.Extensions.TryGetValue("instances", out var value) ? []
        : value is JsonElement element ? element.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList()
        : value as IReadOnlyList<string> ?? [];

    private static PluginsController CreateController(IPluginManagementService service)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginsController(
            pluginManagementService: service,
            auditWriter: Substitute.For<IAuditWriter>(),
            pluginDiagnosticsService: null!,
            pluginViewService: null!,
            diagnosticsViewOptions: Options.Create(new PluginDiagnosticsViewOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
