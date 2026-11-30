using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginNavigationControllerTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");

    [Fact]
    public async Task GetNavigation_returns_200_with_aggregated_entries()
    {
        var service = Substitute.For<IPluginManagementService>();
        var instanceId = Guid.NewGuid();
        service.GetNavigationEntriesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new[] { new PluginNavEntryResponse(instanceId, "plugin.matter", "Matter", "status", "hub") });
        var controller = CreateController(service, WithUser(UserId));

        var result = await controller.GetNavigation(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeAssignableTo<IReadOnlyCollection<PluginNavEntryResponse>>().Subject;
        body.Should().ContainSingle(e =>
            e.InstanceId == instanceId && e.PluginTypeId == "plugin.matter"
            && e.Label == "Matter" && e.ViewId == "status" && e.Icon == "hub");
    }

    [Fact]
    public async Task GetNavigation_returns_403_when_permission_denied()
    {
        var service = Substitute.For<IPluginManagementService>();
        service.GetNavigationEntriesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyCollection<PluginNavEntryResponse>>(_ => throw new UnauthorizedAccessException("denied"));
        var controller = CreateController(service, WithUser(UserId));

        var result = await controller.GetNavigation(CancellationToken.None);

        var obj = result.Result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task GetNavigation_returns_401_when_no_user_claim()
    {
        var service = Substitute.For<IPluginManagementService>();
        var controller = CreateController(service, new ClaimsPrincipal(new ClaimsIdentity()));

        var result = await controller.GetNavigation(CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedObjectResult>();
        await service.DidNotReceive().GetNavigationEntriesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static PluginsController CreateController(
        IPluginManagementService service,
        ClaimsPrincipal user)
    {
        var httpContext = new DefaultHttpContext
        {
            User = user,
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginsController(
            pluginManagementService: service,
            auditWriter: null!,
            pluginDiagnosticsService: null!,
            pluginViewService: null!,
            diagnosticsViewOptions: Options.Create(new PluginDiagnosticsViewOptions()))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext,
            },
        };
    }

    private static ClaimsPrincipal WithUser(Guid userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test"));
}
