using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authorization;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Plugins.Operations;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class IntegrationFailureTextTests
{
    private const string Failure = "broker.local refused ref:vault:app#KEY";

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, WithheldText.Marker)]
    [InlineData(PermissionCodes.IntegrationsManage, Failure)]
    public async Task Why_a_plugin_operation_failed_is_told_only_to_a_manager(string held, string shown)
    {
        var operation = new PluginOperation(
            PluginOperationKind.Install, "acme", null, null, "1.0.0", Guid.NewGuid(), "replica", DateTimeOffset.UnixEpoch);
        operation.Conclude(PluginOperationOutcome.Failed, "install_failed", Failure, DateTimeOffset.UnixEpoch);
        var operations = Substitute.For<IPluginOperations>();
        operations.LatestPerTypeAsync(Arg.Any<CancellationToken>()).Returns([operation]);

        var result = await As(new PluginOperationsController(operations), held).List(CancellationToken.None);

        var listed = result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginOperationDto>>().Which.Should().ContainSingle().Which;
        listed.ReasonCode.Should().Be("install_failed");
        listed.Reason.Should().Be(shown);
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, WithheldText.Marker)]
    [InlineData(PermissionCodes.IntegrationsManage, Failure)]
    public async Task Why_a_publisher_index_did_not_sync_is_told_only_to_a_manager(string held, string shown)
    {
        var service = Substitute.For<IResourceIndexService>();
        service.GetIndexesAsync(Arg.Any<CancellationToken>()).Returns([
            new ResourceIndexDto(Guid.NewGuid(), "Index", "https://example.test/index.json", "main", 0, null, true, null, null, null,
                Failure, 0, Guid.NewGuid(), DateTimeOffset.UnixEpoch),
        ]);

        var result = await As(new ResourceIndexesController(service, Substitute.For<IHostApplicationLifetime>()), held)
            .GetIndexes(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeAssignableTo<IReadOnlyCollection<ResourceIndexDto>>().Which.Should().ContainSingle()
            .Which.LastSyncError.Should().Be(shown);
    }

    private static TController As<TController>(TController controller, string held)
        where TController : ControllerBase
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(AuthenticationConstants.PermissionsClaim, held),
            ],
            "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }
}
