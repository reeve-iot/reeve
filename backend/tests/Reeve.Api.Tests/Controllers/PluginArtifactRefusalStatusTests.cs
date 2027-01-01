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
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginArtifactRefusalStatusTests
{
    private static readonly Guid UserId = Guid.Parse("c3c3c3c3-3333-4333-8333-333333333333");
    private static readonly Guid RepoId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");
    private const string PluginTypeId = "acme-widgets";

    private const string Digest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static IEnumerable<PluginInstallFailedException> Refusals() =>
    [
        new PluginArtifactTooLargeException(Digest, 4096, 1024),
        new PluginArtifactDigestMismatchException(Digest, OtherDigest),
        new PluginArtifactNotStoredException(Digest, PluginArtifactStore.KeyFor(Digest), 4096, null),
        new PluginArtifactStoreMigratingException(Digest, new InvalidOperationException("migration in progress")),
    ];

    private static Dictionary<string, Refusal> Expected() => new()
    {
        [PluginArtifactTooLargeException.ArtifactTooLargeReason] =
            Permanent(PluginArtifactTooLargeException.ArtifactTooLargeReason),
        [PluginArtifactDigestMismatchException.ArtifactDigestMismatchReason] =
            Permanent(PluginArtifactDigestMismatchException.ArtifactDigestMismatchReason),
        [PluginArtifactNotStoredException.ArtifactNotStoredReason] =
            Permanent(PluginArtifactNotStoredException.ArtifactNotStoredReason),
        [PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason] = new Refusal(
            StatusCodes.Status503ServiceUnavailable,
            StatusCodes.Status503ServiceUnavailable,
            PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason,
            PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason),
    };

    private static Refusal Permanent(string reason) => new(
        StatusCodes.Status422UnprocessableEntity,
        StatusCodes.Status422UnprocessableEntity,
        reason,
        reason);

    [Fact]
    public async Task Repository_install_separates_the_transient_artifact_refusal_from_the_permanent_ones()
    {
        var actual = new Dictionary<string, Refusal>();
        foreach (var refusal in Refusals())
        {
            var service = Substitute.For<IPluginRepositoryService>();
            service.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
                .ThrowsAsyncForAnyArgs(refusal);

            var result = await CreateRepositoriesController(service)
                .Install(RepoId, new InstallPluginFromRepositoryRequest("1.0.0", "Matter"), CancellationToken.None);

            actual[refusal.Reason] = Describe(result.Result);
        }

        actual.Should().BeEquivalentTo(Expected());
    }

    [Theory]
    [InlineData(PluginInstallFailedException.InstallPoolNotAnsweringReason, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(PluginInstallFailedException.NoPluginPoolReason, StatusCodes.Status409Conflict)]
    [InlineData(PluginInstallFailedException.InstallPoolRequiredReason, StatusCodes.Status409Conflict)]
    [InlineData(PluginInstallFailedException.InstallPoolDiffersReason, StatusCodes.Status409Conflict)]
    [InlineData(PluginInstallFailedException.PoolPythonUnfitReason, StatusCodes.Status409Conflict)]
    [InlineData(PluginInstallFailedException.ContainerSourceDiffersReason, StatusCodes.Status409Conflict)]
    public async Task A_refusal_about_the_plugin_pool_has_one_status_for_repository_and_auto_update_endpoints(string reason, int status)
    {
        var refusal = new PluginInstallFailedException(reason, "The plugin pool refuses.");
        var expected = new Refusal(
            status,
            status,
            refusal.Reason,
            refusal.Reason);

        var repositoryService = Substitute.For<IPluginRepositoryService>();
        repositoryService.InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(refusal);
        var repositoryResult = await CreateRepositoriesController(repositoryService)
            .Install(RepoId, new InstallPluginFromRepositoryRequest("1.0.0", "Matter"), CancellationToken.None);

        var marketplaceService = Substitute.For<IPluginMarketplaceService>();
        marketplaceService.ApproveAutoUpdateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(refusal);
        var marketplaceResult = await CreateAutoUpdateController(marketplaceService)
            .Approve(PluginTypeId, new ResolveParkedAutoUpdateRequest("2.0.0"), CancellationToken.None);

        Describe(repositoryResult.Result).Should().BeEquivalentTo(expected);
        Describe(marketplaceResult.Result).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Auto_update_approval_separates_the_transient_artifact_refusal_from_the_permanent_ones()
    {
        var actual = new Dictionary<string, Refusal>();
        foreach (var refusal in Refusals())
        {
            var service = Substitute.For<IPluginMarketplaceService>();
            service.ApproveAutoUpdateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), cancellationToken: Arg.Any<CancellationToken>())
                .ThrowsAsyncForAnyArgs(refusal);

            var result = await CreateAutoUpdateController(service).Approve(PluginTypeId, new ResolveParkedAutoUpdateRequest("2.0.0"), CancellationToken.None);

            actual[refusal.Reason] = Describe(result.Result);
        }

        actual.Should().BeEquivalentTo(Expected());
    }

    [Fact]
    public async Task Auto_update_rejection_separates_the_transient_artifact_refusal_from_the_permanent_ones()
    {
        var actual = new Dictionary<string, Refusal>();
        foreach (var refusal in Refusals())
        {
            var service = Substitute.For<IPluginMarketplaceService>();
            service.RejectAutoUpdateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), cancellationToken: Arg.Any<CancellationToken>())
                .ThrowsAsyncForAnyArgs(refusal);

            var result = await CreateAutoUpdateController(service).Reject(PluginTypeId, new ResolveParkedAutoUpdateRequest("2.0.0"), CancellationToken.None);

            actual[refusal.Reason] = Describe(result.Result);
        }

        actual.Should().BeEquivalentTo(Expected());
    }

    private static Refusal Describe(IActionResult? result)
    {
        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        return new Refusal(
            objectResult.StatusCode ?? 0,
            problem.Status,
            problem.Extensions.TryGetValue("errorCode", out var errorCode) ? errorCode : null,
            problem.Extensions.TryGetValue("reason", out var reason) ? reason : null);
    }

    private sealed record Refusal(int ResponseStatus, int? BodyStatus, object? ErrorCode, object? Reason);

    private static PluginRepositoriesController CreateRepositoriesController(IPluginRepositoryService service) =>
        new(service, Substitute.For<IHostApplicationLifetime>())
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext() },
        };

    private static PluginAutoUpdateController CreateAutoUpdateController(IPluginMarketplaceService service) =>
        new(service)
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext() },
        };

    private static DefaultHttpContext AuthenticatedContext() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
        RequestServices = new ServiceCollection().BuildServiceProvider(),
    };
}
