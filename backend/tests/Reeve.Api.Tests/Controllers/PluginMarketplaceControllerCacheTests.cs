using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginMarketplaceControllerCacheTests
{
    private static readonly Guid ActorUserId = Guid.NewGuid();
    private static readonly Guid RepositoryId = Guid.NewGuid();

    private readonly IPluginMarketplaceService service = Substitute.For<IPluginMarketplaceService>();

    [Fact]
    public async Task Detail_IsNeverStoredByTheBrowser()
    {
        service.GetDetailAsync(ActorUserId, RepositoryId, Arg.Any<CancellationToken>()).Returns(Detail());
        var controller = CreateController();

        var result = await controller.Detail(RepositoryId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    private PluginMarketplaceController CreateController()
    {
        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, ActorUserId.ToString()) },
            authenticationType: "test");
        return new PluginMarketplaceController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
            },
        };
    }

    private static PluginMarketplaceDetailDto Detail() => new(
        RepositoryId: RepositoryId,
        Slug: "matter",
        DisplayName: "Matter",
        Author: null,
        Description: null,
        ReadmeUrl: null,
        LatestVersion: "3.1.1",
        SignatureStatus: "Unsigned",
        Capabilities: [],
        ScreenshotUrls: [],
        IconUrl: null,
        InstallCount: 1,
        LastUpdatedUtc: DateTimeOffset.UnixEpoch,
        ManifestJson: "{}",
        Releases: [],
        InstalledInstances: [],
        AutoUpdateMode: "FollowLatestMinor",
        IsInstalled: true,
        InstalledVersion: "3.1.1");
}
