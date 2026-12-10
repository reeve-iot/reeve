using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Tests.Controllers;

public sealed class OnboardingControllerTests
{
    private static readonly Guid UserId = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task The_wizard_is_offered_only_to_a_caller_who_may_manage_the_home(bool managesHome, bool expectedShouldShow)
    {
        var onboarding = Substitute.For<IOnboardingService>();
        onboarding.GetStatusAsync(UserId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OnboardingStatusResponse(true, "Etc/UTC", "en-US", "USD", false));
        var controller = CreateController(onboarding, managesHome ? [PermissionCodes.HomeManage] : []);

        var result = await controller.GetStatus(null, null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<OnboardingStatusResponse>().Subject;
        body.ShouldShow.Should().Be(expectedShouldShow);
    }

    [Fact]
    public async Task A_first_room_is_refused_without_the_rooms_permission()
    {
        var onboarding = Substitute.For<IOnboardingService>();
        var controller = CreateController(onboarding, [PermissionCodes.HomeManage]);

        var result = await controller.Complete(Request(firstRoomName: "Kitchen"), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await onboarding.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default);
    }

    [Theory]
    [InlineData("Kitchen")]
    [InlineData(null)]
    public async Task Completion_reaches_the_service_when_every_requested_part_is_permitted(string? firstRoomName)
    {
        var onboarding = Substitute.For<IOnboardingService>();
        onboarding.CompleteAsync(UserId, Arg.Any<CompleteOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CompleteOnboardingResponse(false, "skipped"));
        var controller = CreateController(
            onboarding,
            firstRoomName is null ? [PermissionCodes.HomeManage] : [PermissionCodes.HomeManage, PermissionCodes.RoomsManage]);

        var result = await controller.Complete(Request(firstRoomName), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await onboarding.Received(1).CompleteAsync(UserId, Arg.Any<CompleteOnboardingRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_second_completion_answers_conflict()
    {
        var onboarding = Substitute.For<IOnboardingService>();
        onboarding.CompleteAsync(UserId, Arg.Any<CompleteOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns<CompleteOnboardingResponse>(_ => throw new OnboardingAlreadyCompletedException());
        var controller = CreateController(onboarding, [PermissionCodes.HomeManage]);

        var result = await controller.Complete(Request(), CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_caller_who_may_manage_the_home_can_skip_setup(bool managesHome)
    {
        var onboarding = Substitute.For<IOnboardingService>();
        var controller = CreateController(onboarding, managesHome ? [PermissionCodes.HomeManage] : []);

        var result = await controller.Skip(CancellationToken.None);

        if (managesHome)
        {
            result.Should().BeOfType<OkResult>();
            await onboarding.Received(1).SkipAsync(UserId, Arg.Any<CancellationToken>());
        }
        else
        {
            result.Should().BeOfType<ForbidResult>();
            await onboarding.DidNotReceiveWithAnyArgs().SkipAsync(default, default);
        }
    }

    private static CompleteOnboardingRequest Request(string? firstRoomName = null) =>
        new(HomeName: null, Timezone: "Etc/UTC", Locale: "en-US", Currency: "USD", FirstRoomName: firstRoomName, ChoseDemo: false);

    private static OnboardingController CreateController(IOnboardingService onboarding, string[] permissionCodes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(ReeveAuthorizationPolicies.Add);
        var authorization = services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, UserId.ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            .. permissionCodes.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)),
        ];
        return new(onboarding, authorization)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                },
            },
        };
    }
}
