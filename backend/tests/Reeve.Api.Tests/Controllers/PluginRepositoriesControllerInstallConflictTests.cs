using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginRepositoriesControllerInstallConflictTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private static readonly Guid RepoId = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");

    [Fact]
    public async Task Install_in_progress_is_a_409_carrying_its_error_code()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        service.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginInstallFailedException(
                PluginInstallFailedException.InstallInProgressReason,
                "Another install of 'matter' is already running."));

        var result = await CreateController(service).Install(RepoId, Request(), CancellationToken.None);

        var status = result.Result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(StatusCodes.Status409Conflict,
            "a lock held by a peer is a conflict the operator can retry, not an unprocessable request");
        var problem = status.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status409Conflict, "the body's status must agree with the response line");
        problem.Extensions["errorCode"].Should().Be(PluginInstallFailedException.InstallInProgressReason);
    }

    [Fact]
    public async Task Host_builds_mixed_is_a_409_carrying_its_error_code()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        service.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginInstallFailedException(
                PluginInstallFailedException.HostBuildsMixedReason,
                "The live replicas run different host builds."));

        var result = await CreateController(service).Install(RepoId, Request(), CancellationToken.None);

        var status = result.Result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(StatusCodes.Status409Conflict, "a host rollout ends by itself, and the same request then succeeds");
        status.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions["errorCode"].Should().Be(PluginInstallFailedException.HostBuildsMixedReason);
    }

    [Fact]
    public async Task Approving_a_parked_update_across_two_host_builds_is_a_409()
    {
        var service = Substitute.For<IPluginMarketplaceService>();
        service.ApproveAutoUpdateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginInstallFailedException(
                PluginInstallFailedException.HostBuildsMixedReason,
                "The live replicas run different host builds."));
        var controller = new PluginAutoUpdateController(service)
        {
            ControllerContext = CreateController(Substitute.For<IPluginRepositoryService>()).ControllerContext,
        };

        var result = await controller.Approve("matter", new ResolveParkedAutoUpdateRequest("2.0.0"), CancellationToken.None);

        var status = result.Result.Should().BeOfType<ObjectResult>().Subject;
        status.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        status.Value.Should().BeOfType<ProblemDetails>().Which.Status.Should().Be(StatusCodes.Status409Conflict);
    }

    [Theory]
    [InlineData(PluginInstallFailedException.InstanceDeletedReason)]
    [InlineData(PluginInstallFailedException.PluginDirectoryNotWritableReason)]
    public async Task A_refusal_the_operator_clears_is_a_409_from_an_install_and_from_an_approve(string reason)
    {
        var failure = new PluginInstallFailedException(reason, "The install was refused.");
        var repositories = Substitute.For<IPluginRepositoryService>();
        repositories.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(failure);
        var marketplace = Substitute.For<IPluginMarketplaceService>();
        marketplace.ApproveAutoUpdateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(failure);
        var approvals = new PluginAutoUpdateController(marketplace)
        {
            ControllerContext = CreateController(Substitute.For<IPluginRepositoryService>()).ControllerContext,
        };

        var installed = await CreateController(repositories).Install(RepoId, Request(), CancellationToken.None);
        var approved = await approvals.Approve("matter", new ResolveParkedAutoUpdateRequest("2.0.0"), CancellationToken.None);

        foreach (var result in new[] { installed.Result, approved.Result })
        {
            var status = result.Should().BeOfType<ObjectResult>().Subject;
            status.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            status.Value.Should().BeOfType<ProblemDetails>()
                .Which.Extensions["errorCode"].Should().Be(reason);
        }
    }

    [Fact]
    public async Task An_unrecognised_install_failure_still_maps_to_422()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        service.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new PluginInstallFailedException("invalid_manifest", "Manifest root must be an object."));

        var result = await CreateController(service).Install(RepoId, Request(), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
    }

    private static InstallPluginFromRepositoryRequest Request() => new("1.0.0", "Matter");

    private static PluginRepositoriesController CreateController(IPluginRepositoryService service)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginRepositoriesController(service, Substitute.For<IHostApplicationLifetime>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
