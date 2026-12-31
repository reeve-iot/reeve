using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class HelpersControllerReadingDeviceTests
{
    private static readonly Guid UserId = Guid.Parse("33333333-0000-0000-0000-000000000000");
    private static readonly Guid DeviceId = Guid.Parse("33333333-0000-0000-0000-000000000001");
    private static readonly Guid HiddenDeviceId = Guid.Parse("33333333-0000-0000-0000-000000000002");
    private readonly IHelperService service = Substitute.For<IHelperService>();

    private HelpersController Controller()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.FilterDevicesWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlySet<Guid>>(call.Arg<IReadOnlyCollection<Guid>>().ToHashSet()));
        var access = Substitute.For<IConfigView<AccessState>>();
        access.Current.Returns(AccessState.Build(new AccessRows(
            [(UserId, UserStatus.Active)], [(UserId, PermissionCodes.DevicesView)],
            [(UserId, HiddenDeviceId, DeviceAccessOverrideMode.Hidden)], [], [])));
        var home = Substitute.For<IFeatureConfig<HomeConfig>>();
        home.TryGet().Returns(new HomeConfig("Home", null, null, 100, "UTC", null, null));
        var accessContexts = new DeviceAccessContextProvider(
            access,
            authorization,
            Substitute.For<ICurrentUserAccessor>(),
            home,
            NullLogger<DeviceAccessContextProvider>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test"));
        return new(service, Substitute.For<IHelperExpressionPreviewService>(), authorization, accessContexts, Substitute.For<ISystemClock>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } },
        };
    }

    private static HelperDto Helper(string name, Guid? attachedTo) =>
        new(Guid.NewGuid(), "Boolean", name, name, "false", "{}", attachedTo, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static IEnumerable<string> Names(ActionResult<IReadOnlyCollection<HelperDto>> answer) =>
        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IEnumerable<HelperDto>>()
            .Which.Select(helper => helper.Name);

    [Fact]
    public async Task A_caller_who_cannot_view_the_device_is_told_of_no_helper()
    {
        var answer = await Controller().ListReadingDevice(HiddenDeviceId, CancellationToken.None);

        Names(answer).Should().BeEmpty();
        await service.DidNotReceiveWithAnyArgs().ListReadingDeviceAsync(default, default);
    }

    [Fact]
    public async Task A_helper_of_a_hidden_device_is_left_out()
    {
        service.ListReadingDeviceAsync(DeviceId, Arg.Any<CancellationToken>())
            .Returns([Helper("free", null), Helper("visible", DeviceId), Helper("secret", HiddenDeviceId)]);

        var answer = await Controller().ListReadingDevice(DeviceId, CancellationToken.None);

        Names(answer).Should().BeEquivalentTo(["free", "visible"]);
    }
}
