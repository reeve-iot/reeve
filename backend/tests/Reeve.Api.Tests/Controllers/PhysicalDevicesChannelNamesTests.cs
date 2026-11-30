using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PhysicalDevicesChannelNamesTests
{
    private readonly ILogicalDeviceService devices = Substitute.For<ILogicalDeviceService>();

    private PhysicalDevicesController Controller() => new(
        Substitute.For<IPhysicalDeviceService>(), Substitute.For<ISourceTargetedCommandDispatcher>(), devices,
        Substitute.For<IWorkloadObservationDiagnostics>(), Substitute.For<IAuthorizationService>())
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")),
            },
        },
    };

    private static readonly RenamePhysicalChannelsRequest Request = new(new Dictionary<string, string?> { ["outlet.channels[1].isOn"] = "Lamp" });

    private async Task<int?> StatusOfAsync(Exception refusal)
    {
        devices.RenameSourceChannelsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(refusal));

        var result = await Controller().RenameChannels(Guid.NewGuid(), Request, CancellationToken.None);

        return (result.Result as ObjectResult)?.StatusCode;
    }

    [Fact]
    public async Task A_channel_the_device_does_not_report_is_a_bad_request()
        => (await StatusOfAsync(new ArgumentException("This device does not report a channel."))).Should().Be(StatusCodes.Status400BadRequest);

    [Fact]
    public async Task An_unknown_source_is_not_found()
        => (await StatusOfAsync(new DeviceSourceNotFoundException(Guid.NewGuid(), Guid.NewGuid()))).Should().Be(StatusCodes.Status404NotFound);

    [Fact]
    public async Task A_caller_who_may_not_manage_the_device_is_forbidden()
        => (await StatusOfAsync(new LogicalDeviceForbiddenException(Guid.NewGuid(), Guid.NewGuid()))).Should().Be(StatusCodes.Status403Forbidden);
}
