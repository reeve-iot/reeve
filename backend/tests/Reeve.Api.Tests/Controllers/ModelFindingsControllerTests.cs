using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Http;
using Reeve.Api.Controllers;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Household;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Api.Tests.Controllers;

public sealed class ModelFindingsControllerTests
{
    [Fact]
    public async Task Get_returns_open_findings_for_the_requested_object()
    {
        var id = Guid.NewGuid();
        var finding = new DeviceModelFinding(Guid.NewGuid(), Guid.NewGuid(), "automation", id,
            "trigger.channel:1", "device.channel.missing", "Channel is missing", FindingSeverity.Error, null,
            DateTimeOffset.UnixEpoch);
        var query = Substitute.For<IDeviceModelFindingQuery>();
        query.ReadForObjectAsync("automation", id, Arg.Any<CancellationToken>()).Returns([finding]);
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        visibility.CanSeeObjectAsync(Arg.Any<Guid>(), "automation", id, Arg.Any<CancellationToken>()).Returns(true);
        visibility.FilterVisibleDevicesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var authz = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authz.FilterDevicesWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var controller = new ModelFindingsController(query, visibility, authz)
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext(Guid.NewGuid()) },
        };

        var result = await controller.Get("automation", id, CancellationToken.None);

        var dto = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<DeviceModelFindingDto>>().Subject;
        dto.Should().ContainSingle().Which.Code.Should().Be("device.channel.missing");
        await query.Received(1).ReadForObjectAsync("automation", id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_names_the_object_that_owns_each_finding()
    {
        var sceneId = Guid.NewGuid();
        var finding = new DeviceModelFinding(Guid.NewGuid(), Guid.NewGuid(), "scene", sceneId,
            "action:a", "device.channel.missing", "Channel 3 of device 'Hall' is no longer declared.", FindingSeverity.Error, null,
            DateTimeOffset.UnixEpoch);
        var query = Substitute.For<IDeviceModelFindingQuery>();
        query.ReadForObjectAsync("scene", sceneId, Arg.Any<CancellationToken>()).Returns([finding]);
        query.ReadObjectNamesAsync(Arg.Any<IReadOnlyCollection<DeviceModelFindingObject>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<DeviceModelFindingObject, string> { [new("scene", sceneId)] = "Movie night" });
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        visibility.CanSeeObjectAsync(Arg.Any<Guid>(), "scene", sceneId, Arg.Any<CancellationToken>()).Returns(true);
        visibility.FilterVisibleDevicesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var authz = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authz.FilterDevicesWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var controller = new ModelFindingsController(query, visibility, authz)
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext(Guid.NewGuid()) },
        };

        var result = await controller.Get("scene", sceneId, CancellationToken.None);

        var dto = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<DeviceModelFindingDto>>().Subject;
        dto.Should().ContainSingle().Which.ObjectName.Should().Be("Movie night");
    }

    [Fact]
    public async Task Get_reads_the_findings_of_a_utility_meter_with_its_name()
    {
        var meterId = Guid.NewGuid();
        var finding = new DeviceModelFinding(Guid.NewGuid(), Guid.NewGuid(), "utility-meter", meterId,
            "metric:sensor.energy", "device.capability.missing", "Capability 'sensor.energy' of device 'Plug' is no longer declared.",
            FindingSeverity.Error, null, DateTimeOffset.UnixEpoch);
        var query = Substitute.For<IDeviceModelFindingQuery>();
        query.ReadForObjectAsync("utility-meter", meterId, Arg.Any<CancellationToken>()).Returns([finding]);
        query.ReadObjectNamesAsync(Arg.Any<IReadOnlyCollection<DeviceModelFindingObject>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<DeviceModelFindingObject, string> { [new("utility-meter", meterId)] = "Mains" });
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        visibility.CanSeeObjectAsync(Arg.Any<Guid>(), "utility-meter", meterId, Arg.Any<CancellationToken>()).Returns(true);
        visibility.FilterVisibleDevicesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var authz = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authz.FilterDevicesWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<Guid>((IReadOnlyCollection<Guid>)call[1]!));
        var controller = new ModelFindingsController(query, visibility, authz)
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext(Guid.NewGuid()) },
        };

        var result = await controller.Get("utility-meter", meterId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<DeviceModelFindingDto>>().Subject
            .Should().ContainSingle().Which.ObjectName.Should().Be("Mains");
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    public async Task Get_rejects_an_invalid_object_type(string objectType)
    {
        var query = Substitute.For<IDeviceModelFindingQuery>();
        var controller = new ModelFindingsController(query, Substitute.For<IDeviceModelFindingVisibility>(), Substitute.For<Reeve.Application.Authorization.IAuthorizationService>());

        var result = await controller.Get(objectType, Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestResult>();
        await query.DidNotReceive().ReadForObjectAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_hides_findings_for_an_object_the_caller_cannot_see()
    {
        var objectId = Guid.NewGuid();
        var query = Substitute.For<IDeviceModelFindingQuery>();
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        visibility.CanSeeObjectAsync(Arg.Any<Guid>(), "automation", objectId, Arg.Any<CancellationToken>()).Returns(false);
        var controller = new ModelFindingsController(query, visibility, Substitute.For<Reeve.Application.Authorization.IAuthorizationService>())
        {
            ControllerContext = new ControllerContext { HttpContext = AuthenticatedContext(Guid.NewGuid()) },
        };

        var result = await controller.Get("automation", objectId, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
        await query.DidNotReceive().ReadForObjectAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Device_endpoint_refuses_a_caller_without_a_user_identity()
    {
        var devices = Substitute.For<IDeviceService>();
        var query = Substitute.For<IDeviceModelFindingQuery>();
        var controller = new DevicesController(devices, Substitute.For<IHouseholdService>(),
            new LeanDeviceListWriter(Options.Create(new JsonOptions())), query, Substitute.For<IDeviceModelFindingVisibility>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.GetModelFindings(Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
        await devices.DidNotReceive().GetTypedDeviceAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await query.DidNotReceive().ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static DefaultHttpContext AuthenticatedContext(Guid userId)
    {
        var context = new DefaultHttpContext();
        context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString())], "test"));
        return context;
    }
}
