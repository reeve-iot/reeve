using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Preview;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadDeviceDiscoveryControllerTests
{
    private readonly IWorkloadDeviceDiscoveryService service = Substitute.For<IWorkloadDeviceDiscoveryService>();

    [Fact]
    public async Task The_acknowledged_device_discovery_is_refused_and_runs_nothing_while_privileged_install_is_switched_off()
    {
        var controller = new WorkloadDeviceDiscoveryController(service, DeploymentCapabilities.Off(CapabilitySwitches.PrivilegedInstall));

        var act = () => controller.Discover(new WorkloadDeviceDiscoveryRequest { Acknowledged = true }, CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("privileged-install");
        await service.DidNotReceiveWithAnyArgs().DiscoverDevicesAsync(default, default);
    }

    [Fact]
    public async Task The_unacknowledged_disclosure_still_answers_while_privileged_install_is_switched_off()
    {
        var controller = new WorkloadDeviceDiscoveryController(service, DeploymentCapabilities.Off(CapabilitySwitches.PrivilegedInstall));

        var result = await controller.Discover(new WorkloadDeviceDiscoveryRequest { Acknowledged = false }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await service.Received(1).DiscoverDevicesAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Device_discovery_runs_while_privileged_install_is_on()
    {
        var controller = new WorkloadDeviceDiscoveryController(service, DeploymentCapabilities.All);

        var result = await controller.Discover(new WorkloadDeviceDiscoveryRequest { Acknowledged = true }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await service.Received(1).DiscoverDevicesAsync(true, Arg.Any<CancellationToken>());
    }
}
