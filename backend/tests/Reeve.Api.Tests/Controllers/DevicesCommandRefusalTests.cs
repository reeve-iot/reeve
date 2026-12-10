using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Http;
using Microsoft.AspNetCore.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Household;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Api.Tests.Controllers;

public sealed class DevicesCommandRefusalTests
{
    private readonly IDeviceService _devices = Substitute.For<IDeviceService>();

    private DevicesController Controller()
    {
        var context = new DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")),
        };
        return new DevicesController(_devices, Substitute.For<IHouseholdService>(),
            new LeanDeviceListWriter(Options.Create(new JsonOptions())),
            Substitute.For<IDeviceModelFindingQuery>(), Substitute.For<IDeviceModelFindingVisibility>())
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private static ProblemDetails Problem(ActionResult result) =>
        result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;

    private static readonly CanonicalDeviceCommandRequest Request = new(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);
    private static readonly CanonicalCommandByValueRequest ByValue = new(new Dictionary<string, JsonElement> { ["light.isOn"] = JsonSerializer.SerializeToElement(true) });

    private static Task<DeviceCommandResponse> Refuse(string? code) =>
        Task.FromException<DeviceCommandResponse>(new InvalidDeviceCommandException("Refused.", code));

    private async Task<ActionResult> CommandAsync(string endpoint, string? code)
    {
        var sources = Substitute.For<ISourceTargetedCommandDispatcher>();
        _devices.SendCanonicalCommandAsync(default, default, default!, default, default).ReturnsForAnyArgs(_ => Refuse(code));
        _devices.SendCanonicalCommandFromValuesAsync(default, default, default!, default, default).ReturnsForAnyArgs(_ => Refuse(code));
        sources.SendCanonicalCommandToSourceAsync(default, default, default!, default, default).ReturnsForAnyArgs(_ => Refuse(code));
        sources.SendCanonicalCommandFromValuesToSourceAsync(default, default, default!, default, default).ReturnsForAnyArgs(_ => Refuse(code));
        var physical = new PhysicalDevicesController(Substitute.For<IPhysicalDeviceService>(), sources, Substitute.For<ILogicalDeviceService>(),
            Substitute.For<IWorkloadObservationDiagnostics>(), Substitute.For<IAuthorizationService>())
        {
            ControllerContext = Controller().ControllerContext,
        };

        return endpoint switch
        {
            "device canonical" => (await Controller().SendCanonicalCommand(Guid.NewGuid(), Request, null, CancellationToken.None)).Result!,
            "device by-value" => (await Controller().SendCanonicalCommandByValue(Guid.NewGuid(), ByValue, null, CancellationToken.None)).Result!,
            "source canonical" => (await physical.SendCanonicalCommand(Guid.NewGuid(), Request, null, CancellationToken.None)).Result!,
            "source by-value" => (await physical.SendCanonicalCommandByValue(Guid.NewGuid(), ByValue, null, CancellationToken.None)).Result!,
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };
    }

    [Theory]
    [InlineData("device canonical")]
    [InlineData("device by-value")]
    [InlineData("source canonical")]
    [InlineData("source by-value")]
    public async Task A_command_refused_for_its_target_returns_the_named_code(string endpoint)
    {
        var problem = Problem(await CommandAsync(endpoint, "device.channel.missing"));

        problem.Extensions["errorCode"].Should().Be("device.channel.missing");
        problem.Detail.Should().Be("Refused.");
    }

    [Theory]
    [InlineData("device canonical")]
    [InlineData("device by-value")]
    [InlineData("source canonical")]
    [InlineData("source by-value")]
    public async Task A_refusal_that_is_not_about_a_target_carries_no_code(string endpoint)
    {
        var problem = Problem(await CommandAsync(endpoint, null));

        problem.Extensions.Should().NotContainKey("errorCode");
        problem.Detail.Should().Be("Refused.");
    }
}
