using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Workloads.Providers.Docker.Orphans;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadOrphansControllerTests
{
    private readonly IDockerWorkloadOrphanService orphanService = Substitute.For<IDockerWorkloadOrphanService>();

    private WorkloadOrphansController CreateController(IDeploymentCapabilities capabilities) =>
        new(orphanService, NullLogger<WorkloadOrphansController>.Instance, capabilities);

    [Fact]
    public async Task Purge_is_refused_before_the_service_is_called_while_workload_operations_is_switched_off()
    {
        var controller = CreateController(DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations));

        var act = () => controller.Purge(Guid.NewGuid(), acknowledgeForeignInstallation: false, CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await orphanService.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, default);
    }

    [Fact]
    public async Task Purge_reaches_the_service_while_workload_operations_is_on()
    {
        var id = Guid.NewGuid();
        orphanService.PurgeAsync(id, false, Arg.Any<CancellationToken>()).Returns(2);

        var result = await CreateController(DeploymentCapabilities.All).Purge(id, acknowledgeForeignInstallation: false, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await orphanService.Received(1).PurgeAsync(id, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_list_stays_open_while_workload_operations_is_switched_off()
    {
        orphanService.DetectAsync(Arg.Any<CancellationToken>()).Returns([]);
        var controller = CreateController(DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations));

        var result = await controller.List(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }
}
