using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceModelEventsControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_viewer_with_device_access_gets_the_events_in_the_order_the_query_returns_them()
    {
        var deviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var newest = Read(deviceId, Now, [new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, "switch", 2, 5)],
            new Dictionary<ChannelRenumberKey, int?> { [new ChannelRenumberKey("switch", 2)] = 5 });
        var older = Read(deviceId, Now.AddDays(-1), [], new Dictionary<ChannelRenumberKey, int?>());
        var (controller, query, _) = Arrange(userId, DeviceHistoryAccess.Visible);
        query.ReadForDeviceAsync(deviceId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([newest, older]);

        var result = await controller.Get(deviceId, null, CancellationToken.None);

        var dtos = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<DeviceModelEventDto>>().Subject;
        dtos.Select(dto => dto.Id).Should().Equal(newest.Event.Id, older.Event.Id);
        dtos[0].Deltas.Should().ContainSingle().Which.Should().Be(new DeviceModelDeltaDto("channel-renumbered", "Breaking", "switch", 2, 5));
        dtos[0].RenumberMap.Should().ContainSingle().Which.Should().Be(new DeviceModelRenumberDto("switch", 2, 5));
        dtos[0].CreatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public void Every_delta_kind_has_its_own_wire_name_that_is_not_the_fallback()
    {
        var names = Enum.GetValues<DescriptorDeltaKind>().Select(DeviceModelEventsController.WireKind).ToArray();

        names.Should().OnlyHaveUniqueItems().And.NotContain(DeviceModelDeltaKinds.Unknown);
        DeviceModelEventsController.WireKind((DescriptorDeltaKind)999).Should().Be(DeviceModelDeltaKinds.Unknown);
    }

    [Fact]
    public async Task A_viewer_without_device_access_is_refused_and_nothing_is_read()
    {
        var deviceId = Guid.NewGuid();
        var (controller, query, _) = Arrange(Guid.NewGuid(), DeviceHistoryAccess.Hidden);

        var result = await controller.Get(deviceId, null, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
        await query.DidNotReceive().ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_token_scoped_away_from_the_device_is_refused_and_nothing_is_read()
    {
        var (controller, query, authorization) = Arrange(Guid.NewGuid(), DeviceHistoryAccess.Visible);
        authorization.IsDeviceWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await controller.Get(Guid.NewGuid(), null, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
        await query.DidNotReceive().ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plain_viewer_is_refused_the_events_of_a_removed_device()
    {
        var removedDeviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (controller, query, _) = Arrange(userId, DeviceHistoryAccess.Removed, PermissionCodes.DevicesView);

        var result = await controller.Get(removedDeviceId, null, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
        await query.DidNotReceive().ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_caller_with_devices_manage_gets_the_events_of_a_removed_device()
    {
        var removedDeviceId = Guid.NewGuid();
        var (controller, query, _) = Arrange(Guid.NewGuid(), DeviceHistoryAccess.Removed, PermissionCodes.DevicesView, PermissionCodes.DevicesManage);
        query.ReadForDeviceAsync(removedDeviceId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([Read(removedDeviceId, Now.AddDays(-3), [], new Dictionary<ChannelRenumberKey, int?>(), "source-removed")]);

        var result = await controller.Get(removedDeviceId, null, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<DeviceModelEventDto>>().Subject
            .Should().ContainSingle().Which.Origin.Should().Be("source-removed");
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData(0, 100)]
    [InlineData(-5, 100)]
    [InlineData(20, 20)]
    [InlineData(100000, 500)]
    public async Task The_limit_is_bounded_before_it_reaches_the_query(int? requested, int expected)
    {
        var deviceId = Guid.NewGuid();
        var (controller, query, _) = Arrange(Guid.NewGuid(), DeviceHistoryAccess.Visible);
        query.ReadForDeviceAsync(deviceId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);

        await controller.Get(deviceId, requested, CancellationToken.None);

        await query.Received(1).ReadForDeviceAsync(deviceId, expected, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_caller_without_a_user_identity_is_unauthorized()
    {
        var query = Substitute.For<IDeviceModelEventQuery>();
        var controller = new DeviceModelEventsController(query, Substitute.For<IAuthorizationService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.Get(Guid.NewGuid(), null, CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
        await query.DidNotReceive().ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private static (DeviceModelEventsController Controller, IDeviceModelEventQuery Query, IAuthorizationService Authorization) Arrange(Guid userId, DeviceHistoryAccess access, params string[] permissions)
    {
        var query = Substitute.For<IDeviceModelEventQuery>();
        query.ReadDeviceAccessAsync(userId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(access);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(permissions.Length == 0 ? [PermissionCodes.DevicesView] : permissions);
        authorization.IsDeviceWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
        };
        return (new DeviceModelEventsController(query, authorization) { ControllerContext = new ControllerContext { HttpContext = context } },
            query, authorization);
    }

    private static DeviceModelEventRead Read(Guid deviceId, DateTimeOffset createdAt, IReadOnlyList<DescriptorDelta> deltas,
        IReadOnlyDictionary<ChannelRenumberKey, int?> renumbers, string origin = "discovery") =>
        new(new DeviceModelEvent(Guid.NewGuid(), deviceId, Guid.NewGuid(), origin, "Breaking", null, null, "[]", createdAt), deltas, renumbers);
}
