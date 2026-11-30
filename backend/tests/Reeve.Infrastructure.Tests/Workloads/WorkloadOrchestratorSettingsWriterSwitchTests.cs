using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadOrchestratorSettingsWriterSwitchTests
{
    private static WorkloadOrchestratorSettingsWriter Writer(IDeploymentCapabilities capabilities) => new(
        null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
        NullLogger<WorkloadOrchestratorSettingsWriter>.Instance, capabilities);

    [Fact]
    public async Task Pausing_reconciliation_is_refused_for_an_actor_before_anything_is_stored_while_workload_operations_is_switched_off()
    {
        var writer = Writer(DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations));

        var pause = () => writer.SetReconciliationPausedAsync(true);
        var resume = () => writer.SetReconciliationPausedAsync(false);

        (await pause.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await resume.Should().ThrowAsync<CapabilitySwitchedOffException>();
    }

    [Fact]
    public async Task Pausing_reconciliation_is_not_refused_by_the_switch_while_workload_operations_is_on()
    {
        var writer = Writer(DeploymentCapabilities.All);

        var pause = () => writer.SetReconciliationPausedAsync(true);

        await pause.Should().NotThrowAsync<CapabilitySwitchedOffException>();
    }
}
