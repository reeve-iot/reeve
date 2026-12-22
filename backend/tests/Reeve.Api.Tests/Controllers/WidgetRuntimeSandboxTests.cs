using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WidgetRuntimeSandboxTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private static readonly Guid RepositoryId = Guid.Parse("e5e5e5e5-5555-4555-8555-555555555555");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_installed_and_preview_runtime_stays_sandboxed_when_opened_outside_its_frame(bool previewMode)
    {
        var (controller, httpContext) = Controller();

        var result = await controller.GetInstalledRuntime(Guid.NewGuid(), previewMode, CancellationToken.None);

        result.Should().BeOfType<ContentResult>().Which.Content.Should().Contain("console.log('widget')");
        SandboxOf(httpContext).Should().Equal("allow-scripts");
    }

    private static IReadOnlyList<string> SandboxOf(HttpContext httpContext)
    {
        var sandbox = httpContext.Response.Headers.ContentSecurityPolicy.ToString().Split(';')
            .Select(directive => directive.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Single(tokens => tokens[0] == "sandbox");
        return sandbox[1..];
    }

    private static (WidgetsController Controller, HttpContext HttpContext) Controller()
    {
        var bundle = new InstalledWidgetFileContent("widget.js", Encoding.UTF8.GetBytes("console.log('widget')"), "application/javascript");
        var widgets = Substitute.For<IWidgetRepositoryService>();
        widgets.GetInstalledRuntimeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new InstalledWidgetRuntimeContent(["widget.js"]));
        widgets.GetInstalledFileAsync(Arg.Any<Guid>(), "widget.js", Arg.Any<CancellationToken>()).Returns(bundle);
        widgets.GetInstalledRuntimeFromCacheAsync(RepositoryId, "clock", Arg.Any<CancellationToken>())
            .Returns(new InstalledWidgetRuntimeContent(["widget.js"]));
        widgets.GetCacheFileAsync(RepositoryId, "clock", "widget.js", Arg.Any<CancellationToken>()).Returns(bundle);
        var previews = Substitute.For<IWidgetPreviewSessionService>();
        previews.GetAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>()).Returns(call =>
            new WidgetPreviewSessionDto(call.ArgAt<Guid>(0), UserId, RepositoryId, "clock", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)));
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
        };
        return (new WidgetsController(widgets, previews) { ControllerContext = new ControllerContext { HttpContext = httpContext } }, httpContext);
    }
}
