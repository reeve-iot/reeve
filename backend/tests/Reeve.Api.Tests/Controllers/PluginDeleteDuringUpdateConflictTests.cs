using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginDeleteDuringUpdateConflictTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private static readonly Guid TargetId = Guid.NewGuid();
    private static readonly Guid IntentId = Guid.NewGuid();

    [Fact]
    public async Task Delete_instance_during_an_update_answers_409()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.DeleteInstanceAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(PluginUpdateInProgressException.ForInstance(TargetId, IntentId));
        var controller = WithUser(new PluginsController(
            pluginManagementService: service,
            auditWriter: Substitute.For<IAuditWriter>(),
            pluginDiagnosticsService: null!,
            pluginViewService: null!,
            diagnosticsViewOptions: Options.Create(new PluginDiagnosticsViewOptions())));

        await AssertConflictNamingTheUpdateAsync(() => controller.DeleteInstance(TargetId, null, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_instance_whose_devices_feed_utility_meters_answers_409_naming_the_meters()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.DeleteInstanceAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginInstanceFeedsUtilityMetersException(TargetId, "Virtual Devices", ["Main meter", "Heat pump"]));
        var controller = WithUser(new PluginsController(
            pluginManagementService: service,
            auditWriter: Substitute.For<IAuditWriter>(),
            pluginDiagnosticsService: null!,
            pluginViewService: null!,
            diagnosticsViewOptions: Options.Create(new PluginDiagnosticsViewOptions())));

        var (status, problem) = await AnswerAsync(() => controller.DeleteInstance(TargetId, null, CancellationToken.None));

        status.Should().Be(StatusCodes.Status409Conflict);
        problem.Extensions.Should().ContainKey("reason").WhoseValue.Should().Be(PluginInstanceFeedsUtilityMetersException.Reason);
        problem.Extensions["meters"].Should().BeEquivalentTo(new[] { "Main meter", "Heat pump" });
        problem.Detail.Should().Contain("'Main meter'").And.Contain("'Heat pump'");
    }

    [Fact]
    public async Task Delete_repository_during_an_update_answers_409()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        service.DeleteRepositoryAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(PluginUpdateInProgressException.ForRepository(TargetId, IntentId));
        var controller = WithUser(new PluginRepositoriesController(service, Substitute.For<IHostApplicationLifetime>()));

        await AssertConflictNamingTheUpdateAsync(() => controller.Delete(TargetId, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_index_during_an_update_answers_409()
    {
        var service = Substitute.For<IResourceIndexService>();
        service.DeleteIndexAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(PluginUpdateInProgressException.ForRepository(TargetId, IntentId));
        var controller = WithUser(new ResourceIndexesController(service, Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()));

        await AssertConflictNamingTheUpdateAsync(() => controller.DeleteIndex(TargetId, CancellationToken.None));
    }

    private static async Task AssertConflictNamingTheUpdateAsync(Func<Task<IActionResult>> delete)
    {
        var (status, problem) = await AnswerAsync(delete);

        status.Should().Be(StatusCodes.Status409Conflict);
        problem.Status.Should().Be(StatusCodes.Status409Conflict);
        problem.Detail.Should().Contain(TargetId.ToString()).And.Contain(IntentId.ToString());
    }

    private static async Task<(int Status, ProblemDetails Problem)> AnswerAsync(Func<Task<IActionResult>> delete)
    {
        try
        {
            var result = await delete();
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
