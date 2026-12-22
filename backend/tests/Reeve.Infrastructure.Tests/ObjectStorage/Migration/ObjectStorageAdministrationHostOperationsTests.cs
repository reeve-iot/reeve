using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageAdministrationHostOperationsTests
{
    private static readonly SwitchBackendRequest Switch = new("cold", MigrateExistingData: false);

    private static ObjectStorageAdministrationService Service(IDeploymentCapabilities capabilities)
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var follower = new ObjectStorageStateFollower(
            TestObjectStorageHelpers.StateOf(), new FakeClusterBus(), TimeProvider.System, NullLogger<ObjectStorageStateFollower>.Instance);
        return new ObjectStorageAdministrationService(
            scopes, follower, Substitute.For<IBackendCluster>(), capabilities, NullLogger<ObjectStorageAdministrationService>.Instance);
    }

    [Fact]
    public async Task Switching_the_backend_is_refused_while_host_operations_is_switched_off()
    {
        var service = Service(DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        var act = () => service.StartSwitchAsync(Switch);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("host-operations");
    }

    [Fact]
    public async Task Purging_the_old_backend_is_refused_while_host_operations_is_switched_off()
    {
        var service = Service(DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        var act = () => service.PurgeOldBackendAsync();

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("host-operations");
    }

    [Fact]
    public async Task Aborting_a_migration_is_refused_while_host_operations_is_switched_off()
    {
        var service = Service(DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        var act = () => service.AbortMigrationAsync(Guid.NewGuid());

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("host-operations");
    }

    [Fact]
    public async Task Aborting_a_migration_goes_on_to_its_own_work_while_host_operations_is_on()
    {
        var service = Service(DeploymentCapabilities.All);

        var act = () => service.AbortMigrationAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<InvalidOperationException>("the gate passed and the abort reached its database scope, which this harness does not provide");
    }

    [Fact]
    public async Task Switching_the_backend_goes_on_to_its_own_checks_while_host_operations_is_on()
    {
        var service = Service(DeploymentCapabilities.All);

        var act = () => service.StartSwitchAsync(Switch);

        await act.Should().ThrowAsync<BackendSwitchRefusedException>();
    }

    [Fact]
    public async Task Purging_the_old_backend_goes_on_to_its_own_work_while_host_operations_is_on()
    {
        var service = Service(DeploymentCapabilities.All);

        var act = () => service.PurgeOldBackendAsync();

        await act.Should().ThrowAsync<InvalidOperationException>("the gate passed and the purge reached its database scope, which this harness does not provide");
    }

    [Fact]
    public async Task A_system_caller_is_not_refused_while_host_operations_is_switched_off()
    {
        var service = Service(DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        var act = () => service.StartSwitchAsync(Switch, caller: CapabilityCaller.System);

        await act.Should().ThrowAsync<BackendSwitchRefusedException>();
    }
}
