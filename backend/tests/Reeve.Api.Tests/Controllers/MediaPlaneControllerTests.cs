using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authorization;
using Reeve.Application.Cameras;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class MediaPlaneControllerTests
{
    private static readonly Guid AUser = Guid.Parse("2f6b1a3c-9d4e-4a71-8b52-0c3d7e5f9a10");

    [Fact]
    public async Task Status_without_the_view_permission_is_forbidden()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        service.GetStatusAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<MediaPlaneStatusResponse>>(_ => throw new UnauthorizedAccessException());
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetStatus(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Hardware_passes_the_refresh_flag_through()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var controller = ControllerFor(service, AUser);

        await controller.GetHardware(refresh: true, CancellationToken.None);

        await service.Received(1).GetHardwareAsync(AUser, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cameras_without_the_view_permission_is_forbidden()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        service.GetCamerasAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<MediaPlaneCamerasResponse>>(_ => throw new PermissionDeniedException(PermissionCodes.CamerasMediaView));
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetCameras(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Hardware_without_the_view_permission_is_forbidden()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        service.GetHardwareAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns<Task<MediaPlaneHardwareResponse>>(_ => throw new PermissionDeniedException(PermissionCodes.CamerasMediaView));
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetHardware(refresh: false, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task The_forbidden_body_names_neither_the_permission_code_nor_the_denial()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var denial = new PermissionDeniedException(PermissionCodes.CamerasMediaView);
        service.GetStatusAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<MediaPlaneStatusResponse>>(_ => throw denial);
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetStatus(CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status403Forbidden);
        problem.Detail.Should().NotContain(PermissionCodes.CamerasMediaView)
            .And.NotContain("cameras.media")
            .And.NotContain("permission '")
            .And.NotBe(denial.Message);
    }

    [Fact]
    public async Task Every_route_answers_401_when_the_token_carries_no_user_id()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var controller = ControllerFor(service, userId: null);

        IActionResult[] results =
        [
            await controller.GetStatus(CancellationToken.None),
            await controller.GetCameras(CancellationToken.None),
            await controller.GetHardware(refresh: false, CancellationToken.None),
        ];

        results.Should().NotBeEmpty().And.AllSatisfy(result => result.Should().BeOfType<UnauthorizedObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized));
        service.ReceivedCalls().Should().BeEmpty(
            "an unidentified caller must not reach a service whose only permission check is keyed on the user id");
    }

    [Fact]
    public async Task Every_route_passes_the_callers_own_user_id()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var controller = ControllerFor(service, AUser);

        await controller.GetStatus(CancellationToken.None);
        await controller.GetCameras(CancellationToken.None);
        await controller.GetHardware(refresh: false, CancellationToken.None);

        await service.Received(1).GetStatusAsync(AUser, Arg.Any<CancellationToken>());
        await service.Received(1).GetCamerasAsync(AUser, Arg.Any<CancellationToken>());
        await service.Received(1).GetHardwareAsync(AUser, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Hardware_does_not_probe_when_the_flag_is_absent()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var controller = ControllerFor(service, AUser);

        await controller.GetHardware(refresh: false, CancellationToken.None);

        await service.Received(1).GetHardwareAsync(AUser, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void An_omitted_refresh_query_parameter_binds_to_false()
    {
        var refresh = typeof(MediaPlaneController)
            .GetMethod(nameof(MediaPlaneController.GetHardware))!
            .GetParameters()
            .Single(parameter => parameter.Name == "refresh");

        refresh.ParameterType.Should().Be<bool>("a nullable flag would bind absent to null, not false");
        (refresh.HasDefaultValue ? refresh.DefaultValue : false).Should().Be(false);
    }

    [Fact]
    public async Task A_permitted_read_answers_200_with_what_the_service_returned()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var cameras = new MediaPlaneCamerasResponse([], ["orphan/path"]);
        service.GetCamerasAsync(AUser, Arg.Any<CancellationToken>()).Returns(cameras);
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetCameras(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeSameAs(cameras);
    }

    [Fact]
    public void The_class_gates_on_the_access_token_and_the_view_permission_and_nothing_relaxes_it()
    {
        var policies = typeof(MediaPlaneController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(attribute => attribute.Policy)
            .ToList();

        policies.Should().BeEquivalentTo([AuthorizationPolicies.AccessToken, PermissionCodes.CamerasMediaView]);
        typeof(MediaPlaneController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("30d", "30d")]
    [InlineData("24h", "24h")]
    [InlineData(null, "24h")]
    public async Task Viewer_stats_answer_the_window_asked_for_and_a_day_when_none_was(string? asked, string read)
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var stats = new MediaPlaneViewerStatsResponse(
            read, 0, 0, [], new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null),
            new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null));
        service.GetViewerStatsAsync(AUser, read, Arg.Any<CancellationToken>()).Returns(stats);
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetViewerStats(asked, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(stats);
    }

    [Theory]
    [InlineData("7d")]
    [InlineData("")]
    [InlineData("24H")]
    public async Task Viewer_stats_refuse_a_window_nobody_defined_before_reading_anything(string asked)
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        var controller = ControllerFor(service, AUser);

        var result = await controller.GetViewerStats(asked, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Viewer_stats_without_the_view_permission_are_forbidden_and_for_an_unidentified_caller_unauthorized()
    {
        var service = Substitute.For<IMediaPlaneAdministrationService>();
        service.GetViewerStatsAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<MediaPlaneViewerStatsResponse>>(_ => throw new PermissionDeniedException(PermissionCodes.CamerasMediaView));

        var denied = await ControllerFor(service, AUser).GetViewerStats("24h", CancellationToken.None);
        var anonymous = await ControllerFor(service, userId: null).GetViewerStats("24h", CancellationToken.None);

        denied.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        anonymous.Should().BeOfType<UnauthorizedObjectResult>();
        await service.Received(1).GetViewerStatsAsync(AUser, "24h", Arg.Any<CancellationToken>());
    }

    private static MediaPlaneController ControllerFor(IMediaPlaneAdministrationService service, Guid? userId)
    {
        Claim[] claims = userId is null ? [] : [new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString())];
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new MediaPlaneController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
