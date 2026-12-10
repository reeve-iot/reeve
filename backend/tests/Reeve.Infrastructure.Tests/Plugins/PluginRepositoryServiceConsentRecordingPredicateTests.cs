using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceConsentRecordingPredicateTests
{
    private static PluginGrant Grant(bool permitsDeployment) => new(
        System.Guid.NewGuid(), "my-plugin",
        grantedCodes: permitsDeployment ? new[] { DeploymentGrantPrecedence.DeployCode } : [],
        grantedDeviceTypes: [], grantedHosts: [], System.DateTimeOffset.UnixEpoch, installedVersion: "1.0.0");

    [Fact]
    public void An_ordinary_deployment_install_records_its_profile()
    {
        WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
            hasDeployment: true, interceptForWorkloadUpdate: false, isAutoUpdate: false,
            deploymentRequiresApproval: false, Grant(permitsDeployment: true))
            .Should().BeTrue("without this the three refusals below are refusing something that never happens.");
    }

    [Fact]
    public void An_install_that_clamped_the_deploy_code_away_records_nothing()
    {
        WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
            hasDeployment: true, interceptForWorkloadUpdate: false, isAutoUpdate: false,
            deploymentRequiresApproval: false, Grant(permitsDeployment: false))
            .Should().BeFalse("a grant that permits no deployment is consent-ABSENT, whatever the install derived.");
    }

    [Fact]
    public void A_plugin_with_no_deployment_records_nothing()
    {
        WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
            hasDeployment: false, interceptForWorkloadUpdate: false, isAutoUpdate: false,
            deploymentRequiresApproval: false, Grant(permitsDeployment: true))
            .Should().BeFalse("there is no deployment to consent to.");
    }

    [Fact]
    public void An_intercepted_update_leaves_the_profile_to_the_swap_orchestrator()
    {
        WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
            hasDeployment: true, interceptForWorkloadUpdate: true, isAutoUpdate: false,
            deploymentRequiresApproval: false, Grant(permitsDeployment: true))
            .Should().BeFalse("the orchestrator commits the profile once the HealthGate certifies the new sidecar.");
    }

    [Fact]
    public void A_privileged_auto_update_records_nothing_rather_than_auto_consenting()
    {
        WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
            hasDeployment: true, interceptForWorkloadUpdate: false, isAutoUpdate: true,
            deploymentRequiresApproval: true, Grant(permitsDeployment: true))
            .Should().BeFalse("neither approval gate fired, so no workload row is materialized.");
    }
}
