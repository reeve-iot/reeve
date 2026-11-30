using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Household;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Controllers;

public sealed class HomeControllerDemoContentTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");

    [Fact]
    public void SeedDemoContent_requires_the_home_manage_permission()
    {
        var method = typeof(HomeController).GetMethod(nameof(HomeController.SeedDemoContent))!;

        var authorize = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        authorize.Should().ContainSingle(a => a.Policy == PermissionCodes.HomeManage,
            "the demo (re)seed is a household-admin action and must be gated by home.manage");

        method.GetCustomAttributes<HttpPostAttribute>(inherit: false).Should().ContainSingle();
    }

    [Fact]
    public async Task SeedDemoContent_answers_with_the_started_run_for_the_current_user()
    {
        var onboarding = Substitute.For<IOnboardingService>();
        onboarding
            .SeedDemoContentAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DemoContentSeedStatusResponse("reseed-1", DemoContentSeedStates.Queued));

        var controller = CreateController(onboarding, WithUser(UserId));

        var result = await controller.SeedDemoContent(CancellationToken.None);

        await onboarding.Received(1).SeedDemoContentAsync(UserId, Arg.Any<CancellationToken>());
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<DemoContentSeedStatusResponse>().Subject;
        body.RunId.Should().Be("reseed-1");
        body.State.Should().Be(DemoContentSeedStates.Queued);
    }

    [Fact]
    public async Task SeedDemoContent_returns_401_when_no_user_id_claim()
    {
        var onboarding = Substitute.For<IOnboardingService>();
        var controller = CreateController(onboarding, new ClaimsPrincipal(new ClaimsIdentity()));

        var result = await controller.SeedDemoContent(CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedObjectResult>();
        await onboarding.DidNotReceive().SeedDemoContentAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static HomeController CreateController(IOnboardingService onboarding, ClaimsPrincipal user)
    {
        var controller = new HomeController(Substitute.For<IHouseholdService>(), onboarding)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user },
            },
        };
        return controller;
    }

    private static ClaimsPrincipal WithUser(Guid userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test"));
}
