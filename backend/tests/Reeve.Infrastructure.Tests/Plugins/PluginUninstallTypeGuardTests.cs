using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginUninstallTypeGuardTests
{
    private const string PluginTypeId = "acme-agent";
    private const string ModelOnly = "Host=model-only;Database=model-only";

    [Fact]
    public async Task It_refuses_a_caller_without_the_integrations_permission()
    {
        var authorizationService = Substitute.For<IAuthorizationService>();
        authorizationService
            .EnsurePermissionAsync(Arg.Any<Guid>(), PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("integrations.manage")));

        var service = CreateService(authorizationService);

        var act = () => service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>(
            "the permission is checked BEFORE the instances are read, or the refusal hands a caller who may "
            + "not manage integrations the display name of every instance of the type");
    }

    private static PluginManagementService CreateService(IAuthorizationService authorizationService)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(),
                new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IPluginAssemblyChangeStore>(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db,
                DataProtectionProvider.Create(nameof(PluginUninstallTypeGuardTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            authorizationService,
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Substitute.For<IDeploymentConsentStore>(),
            Substitute.For<IWorkloadInstanceRepository>(),
            new WorkloadsDbContext(
                new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(ModelOnly).Options, new WorkloadsStoreOptions()),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
