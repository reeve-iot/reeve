using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Http;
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

public sealed class DeviceCommandDeliveryResultTests
{
    public static TheoryData<string> Endpoints => new()
    {
        "device canonical", "device by-value", "device raw", "source canonical", "source by-value", "source raw",
    };

    private static readonly Guid LogId = Guid.NewGuid();
    private static readonly CanonicalDeviceCommandRequest Request = new(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);
    private static readonly IReadOnlyDictionary<string, JsonElement> Values =
        new Dictionary<string, JsonElement> { ["light.isOn"] = JsonSerializer.SerializeToElement(true) };

    private static DeviceCommandResponse Response(string status, string? reason) =>
        new(LogId, Guid.NewGuid(), "light.isOn", status, reason, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static async Task<ActionResult<DeviceCommandResponse>> CommandAsync(string endpoint, DeviceCommandResponse answer, HttpContext? http = null)
    {
        var devices = Substitute.For<IDeviceService>();
        var sources = Substitute.For<ISourceTargetedCommandDispatcher>();
        devices.SendCanonicalCommandAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);
        devices.SendCanonicalCommandFromValuesAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);
        devices.SetRawPropertiesAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);
        sources.SendCanonicalCommandToSourceAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);
        sources.SendCanonicalCommandFromValuesToSourceAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);
        sources.SetRawPropertiesOnSourceAsync(default, default, default!, default, default).ReturnsForAnyArgs(answer);

        var context = new ControllerContext
        {
            HttpContext = http ?? new DefaultHttpContext(),
        };
        context.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test"));
        var logical = new DevicesController(devices, Substitute.For<IHouseholdService>(),
            new LeanDeviceListWriter(Options.Create(new JsonOptions())),
            Substitute.For<IDeviceModelFindingQuery>(), Substitute.For<IDeviceModelFindingVisibility>())
        {
            ControllerContext = context,
        };
        var physical = new PhysicalDevicesController(Substitute.For<IPhysicalDeviceService>(), sources, Substitute.For<ILogicalDeviceService>(),
            Substitute.For<IWorkloadObservationDiagnostics>(), Substitute.For<IAuthorizationService>())
        {
            ControllerContext = context,
        };

        var id = Guid.NewGuid();
        return endpoint switch
        {
            "device canonical" => await logical.SendCanonicalCommand(id, Request, null, CancellationToken.None),
            "device by-value" => await logical.SendCanonicalCommandByValue(id, new CanonicalCommandByValueRequest(Values), null, CancellationToken.None),
            "device raw" => await logical.SetRawProperties(id, new RawPropertyWriteRequest(Values), null, CancellationToken.None),
            "source canonical" => await physical.SendCanonicalCommand(id, Request, null, CancellationToken.None),
            "source by-value" => await physical.SendCanonicalCommandByValue(id, new CanonicalCommandByValueRequest(Values), null, CancellationToken.None),
            "source raw" => await physical.SetRawProperties(id, new RawPropertyWriteRequest(Values), null, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task A_command_the_plugin_did_not_deliver_answers_502_with_the_reason(string endpoint)
    {
        var http = new DefaultHttpContext();
        var result = await CommandAsync(endpoint, Response("Failed", "not delivered to the simulator (outcome=NoSession)"), http);

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status502BadGateway);
        problem.Detail.Should().Be("The command was not carried out: not delivered to the simulator (outcome=NoSession)");
        problem.Extensions["commandLogId"].Should().Be(LogId);
        problem.Extensions["errorCode"].Should().Be(ReeveControllerBase.CommandFailedErrorCode, "a client tells it from a proxy's bare 502");

        http.Response.StatusCode = StatusCodes.Status502BadGateway;
        ApiRequestLogLevel.GetLevel(http, 0, null).Should().Be(Serilog.Events.LogEventLevel.Warning);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task A_failed_command_without_a_reason_still_answers_502_and_says_it_was_not_delivered(string endpoint)
    {
        var result = await CommandAsync(endpoint, Response("Failed", null));

        var problem = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status502BadGateway);
        problem.Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task A_command_the_plugin_took_answers_200_with_its_log_entry(string endpoint)
    {
        var accepted = Response("Accepted", null);

        var result = await CommandAsync(endpoint, accepted);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(accepted);
    }
}
