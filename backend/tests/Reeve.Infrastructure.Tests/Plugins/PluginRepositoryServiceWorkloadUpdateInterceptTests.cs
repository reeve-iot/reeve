using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadUpdateInterceptTests
{
    [Fact]
    public void Fresh_install_of_a_deployment_plugin_is_NOT_intercepted()
    {
        WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            currentInstalledVersion: null, isUpdate: false, candidateVersion: "1.0.0",
            hasDeployment: true, workloadInstanceCount: 0)
            .Should().BeFalse("a fresh install takes the normal in-place path, no intent.");
    }

    [Fact]
    public void Non_deployment_plugin_update_is_NOT_intercepted()
    {
        WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            currentInstalledVersion: "1.0.0", isUpdate: true, candidateVersion: "1.1.0",
            hasDeployment: false, workloadInstanceCount: 0)
            .Should().BeFalse("a non-deployment update keeps SetInstalledVersion + broadcast, no intent.");
    }

    [Fact]
    public void Deployment_plugin_update_with_instances_IS_intercepted()
    {
        WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            currentInstalledVersion: "1.0.0", isUpdate: true, candidateVersion: "1.1.0",
            hasDeployment: true, workloadInstanceCount: 2)
            .Should().BeTrue("a deployment-bearing update with materialized workloads is routed through the orchestrator.");
    }

    [Fact]
    public void No_op_reinstall_same_version_is_NOT_intercepted()
    {
        WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            currentInstalledVersion: "1.1.0", isUpdate: true, candidateVersion: "1.1.0",
            hasDeployment: true, workloadInstanceCount: 2)
            .Should().BeFalse("a same-version re-install is a no-op — no intent.");
    }

    [Fact]
    public void Deployment_plugin_update_with_NO_instances_yet_is_NOT_intercepted()
    {
        WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            currentInstalledVersion: "1.0.0", isUpdate: true, candidateVersion: "1.1.0",
            hasDeployment: true, workloadInstanceCount: 0)
            .Should().BeFalse("with no materialized workload instances there is nothing to atomically swap — apply in place.");
    }

    [Fact]
    public void The_update_baseline_is_the_installed_record_even_with_no_grant_left()
    {
        var repositoryId = Guid.NewGuid();
        var installations = new[]
        {
            new PluginInstallation(repositoryId, "acme", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch),
        };

        var baseline = WorkloadDeploymentConsent.ResolveUpdateBaseline(installations, "acme");

        baseline.PreviousVersion.Should().Be("1.0.0");
        baseline.IsUpdate.Should().BeTrue();
    }

    [Fact]
    public void A_type_with_no_record_is_a_first_install_not_an_update()
    {
        var other = new PluginInstallation(Guid.NewGuid(), "other", "9.9.9", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var baseline = WorkloadDeploymentConsent.ResolveUpdateBaseline(new[] { other }, "acme");

        baseline.PreviousVersion.Should().BeNull();
        baseline.IsUpdate.Should().BeFalse();
    }
}
