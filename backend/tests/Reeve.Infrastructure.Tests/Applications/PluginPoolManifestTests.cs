using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class PluginPoolManifestTests
{
    private static WorkloadManifest PoolWorkload()
        => new ApplicationTypeCatalog("1.0.0").Find(PluginPoolApplication.TypeId)!.Deployment.Workloads.Should().ContainSingle().Subject;

    [Fact]
    public void The_pool_declares_no_persistent_volume_so_a_provider_can_run_several_replicas()
    {
        PoolWorkload().Volumes.Should().BeEmpty();
    }

    [Fact]
    public void The_pool_keeps_its_plugin_files_on_node_disk_and_its_temporary_files_in_memory()
    {
        var scratch = PoolWorkload().Scratch;

        scratch.Should().ContainSingle(mount => mount.MountPath == "/var/lib/reeve")
            .Which.Should().Match<WorkloadScratchMount>(mount => mount.Medium == ScratchMedium.Disk && mount.Size == "2Gi");
        scratch.Should().ContainSingle(mount => mount.MountPath == "/tmp")
            .Which.Medium.Should().Be(ScratchMedium.Memory);
    }

    [Fact]
    public void The_provider_probes_the_health_endpoint_on_the_health_port_of_the_pool()
    {
        var workload = PoolWorkload();

        workload.Health.Mode.Should().Be(WorkloadHealthMode.Http);
        var probe = workload.Health.Http!;
        probe.LivenessPath.Should().Be("/healthz");
        probe.ReadinessPath.Should().Be("/healthz");
        workload.Network!.Ports.Should().Contain(port => port.Name == "health" && port.Port == probe.Port);
    }
}
