using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Discovery;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadNodeInventoryControllerTests
{
    private static readonly Guid ActorId = Guid.Parse("44444444-4444-4444-8444-444444444444");

    [Fact]
    public void Controller_requires_integrations_manage()
    {
        typeof(WorkloadNodeInventoryController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadNodeInventoryController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task List_without_a_node_returns_every_nodes_devices_projected_to_the_dto()
    {
        var store = Substitute.For<INodeHardwareInventoryStore>();
        store.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("node-a", "usb-serial", "/dev/serial/by-id/usb-Zwave", "Z-Wave stick"),
            Item("node-b", "usb-serial", "/dev/serial/by-id/usb-Matter", null),
        });
        var controller = CreateController(store);

        var result = await controller.List(node: null, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<WorkloadNodeInventoryResponse>().Subject;
        body.Ok.Should().BeTrue();
        body.Devices.Should().HaveCount(2);
        body.Devices.Select(d => d.DevicePath).Should()
            .ContainInOrder("/dev/serial/by-id/usb-Zwave", "/dev/serial/by-id/usb-Matter");
        body.Devices[0].NodeName.Should().Be("node-a");
        body.Devices[0].Label.Should().Be("Z-Wave stick");
        await store.Received(1).GetAllAsync(Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetForNodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_with_a_node_scopes_to_that_node_only()
    {
        var store = Substitute.For<INodeHardwareInventoryStore>();
        store.GetForNodeAsync("node-a", Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("node-a", "usb-serial", "/dev/serial/by-id/usb-Zwave", "Z-Wave stick"),
        });
        var controller = CreateController(store);

        var result = await controller.List(node: "node-a", CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<WorkloadNodeInventoryResponse>().Subject;
        body.Devices.Should().ContainSingle().Which.NodeName.Should().Be("node-a");
        await store.Received(1).GetForNodeAsync("node-a", Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_returns_ok_with_an_empty_list_when_nothing_is_discovered()
    {
        var store = Substitute.For<INodeHardwareInventoryStore>();
        store.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<NodeHardwareInventoryItem>());
        var controller = CreateController(store);

        var result = await controller.List(node: null, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<WorkloadNodeInventoryResponse>().Subject;
        body.Ok.Should().BeTrue();
        body.Devices.Should().BeEmpty();
    }

    private static NodeHardwareInventoryItem Item(string node, string kind, string path, string? label) =>
        new(Guid.NewGuid(), node, kind, path, label, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static WorkloadNodeInventoryController CreateController(INodeHardwareInventoryStore store)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new WorkloadNodeInventoryController(store)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
