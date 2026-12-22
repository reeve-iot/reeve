using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Blueprints;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class RepositorySyncAnswerTests
{
    private static readonly Guid RepositoryId = Guid.NewGuid();

    public static TheoryData<string> Kinds => ["plugin", "blueprint", "widget", "index"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_sync_that_outlasts_the_call_is_answered_as_accepted(string kind) =>
        (await SyncAsync(kind, new TimeoutException())).Should().BeOfType<AcceptedResult>();

    [Theory]
    [InlineData("blueprint")]
    [InlineData("widget")]
    [InlineData("index")]
    public async Task A_failure_the_repository_records_is_answered_as_accepted(string kind) =>
        (await SyncAsync(kind, new RepositorySyncFailedException("The host is down."))).Should().BeOfType<AcceptedResult>();

    [Fact]
    public async Task A_failed_plugin_sync_says_what_went_wrong()
    {
        var result = await SyncAsync("plugin", new PluginInstallFailedException("sync_error", "The registry is down."));

        var answer = result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        answer.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be("The registry is down.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_repository_that_is_gone_is_answered_as_not_found(string kind)
    {
        Exception gone = kind switch
        {
            "plugin" => new PluginInstallFailedException("repository_not_found", "Gone."),
            "blueprint" => new BlueprintRepositoryNotFoundException(RepositoryId),
            "widget" => new WidgetRepositoryNotFoundException(RepositoryId),
            _ => new ResourceIndexNotFoundException(RepositoryId),
        };

        (await SyncAsync(kind, gone)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    private static async Task<IActionResult> SyncAsync(string kind, Exception failure)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        switch (kind)
        {
            case "plugin":
                var plugins = Substitute.For<IPluginRepositoryService>();
                plugins.SyncRepositoryAsync(default, default).ThrowsAsyncForAnyArgs(failure);
                return await WithUser(new PluginRepositoriesController(plugins, lifetime)).Sync(RepositoryId);
            case "blueprint":
                var blueprints = Substitute.For<IBlueprintRepositoryService>();
                blueprints.SyncRepositoryAsync(default, default).ThrowsAsyncForAnyArgs(failure);
                return await WithUser(new BlueprintRepositoriesController(blueprints)).SyncRepository(RepositoryId, CancellationToken.None);
            case "widget":
                var widgets = Substitute.For<IWidgetRepositoryService>();
                widgets.SyncRepositoryAsync(default, default).ThrowsAsyncForAnyArgs(failure);
                return await WithUser(new WidgetRepositoriesController(widgets)).SyncRepository(RepositoryId, CancellationToken.None);
            default:
                var indexes = Substitute.For<IResourceIndexService>();
                indexes.SyncIndexAsync(default, default).ThrowsAsyncForAnyArgs(failure);
                return await WithUser(new ResourceIndexesController(indexes, lifetime)).SyncIndex(RepositoryId);
        }
    }

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")),
            },
        };
        return controller;
    }
}
