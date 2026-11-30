using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Views;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginViewControllerTests
{
    private static readonly Guid UserId = Guid.Parse("c3c3c3c3-3333-4333-8333-333333333333");

    [Fact]
    public async Task GetView_returns_200_with_payload_for_live_view_provider()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetPlugin(instanceId).Returns(new ViewPlugin());
        var controller = CreateController(manager, WithUser(UserId));

        var result = await controller.GetView(instanceId, "status", CancellationToken.None);

        var json = result.Should().BeOfType<JsonResult>().Subject;
        var body = json.Value.Should().BeOfType<PluginViewResponse>().Subject;
        body.InstanceId.Should().Be(instanceId);
        body.ViewId.Should().Be("status");
        body.Label.Should().Be("Status");
        body.Content!.ComponentKind.Should().Be("Markdown");
        body.Content.Payload.Should().Be("# hi");
    }

    [Fact]
    public async Task GetView_returns_404_when_instance_not_live()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        var controller = CreateController(manager, WithUser(UserId));

        var result = await controller.GetView(instanceId, "status", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task GetView_returns_404_for_unknown_view_id()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetPlugin(instanceId).Returns(new ViewPlugin());
        var controller = CreateController(manager, WithUser(UserId));

        var result = await controller.GetView(instanceId, "does-not-exist", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task GetView_returns_403_when_permission_denied()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(UserId, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("denied"));
        var controller = CreateController(manager, WithUser(UserId), authz);

        var result = await controller.GetView(Guid.NewGuid(), "status", CancellationToken.None);

        var obj = result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task GetView_returns_401_when_no_user_claim()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var controller = CreateController(manager, new ClaimsPrincipal(new ClaimsIdentity()));

        var result = await controller.GetView(Guid.NewGuid(), "status", CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
        manager.DidNotReceive().GetPlugin(Arg.Any<Guid>());
    }

    private static PluginsController CreateController(
        IPluginInstanceManager manager,
        ClaimsPrincipal user,
        IAuthorizationService? authz = null)
    {
        authz ??= Substitute.For<IAuthorizationService>();
        var opts = new PluginsOptions();
        var viewService = new PluginViewService(
            manager,
            authz,
            Options.Create(opts),
            NullLogger<PluginViewService>.Instance);

        var httpContext = new DefaultHttpContext
        {
            User = user,
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginsController(
            pluginManagementService: null!,
            auditWriter: null!,
            pluginDiagnosticsService: null!,
            pluginViewService: viewService,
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

    private sealed class ViewPlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> Views => [new PluginViewDescriptor("status", "Status")];

        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) =>
            Task.FromResult(viewId == "status" ? new PluginViewContent("Markdown", "# hi") : null);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
