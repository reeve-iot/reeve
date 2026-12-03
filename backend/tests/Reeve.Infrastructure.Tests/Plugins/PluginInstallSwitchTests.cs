using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration.Managed;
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

public sealed class PluginInstallSwitchTests
{
    private const string ModelOnly = "Host=model-only;Database=model-only";
    private static readonly IDeploymentCapabilities SwitchedOff = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);

    private static IAuthorizationService Denying()
    {
        var authorizationService = Substitute.For<IAuthorizationService>();
        authorizationService
            .EnsurePermissionAsync(Arg.Any<Guid>(), PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("integrations.manage")));
        return authorizationService;
    }

    public static TheoryData<string> RefusedOperations => new()
    {
        "create-instance",
        "delete-instance",
        "uninstall-type",
        "enable-instance",
    };

    private static Task Run(PluginManagementService service, string operation, CapabilityCaller caller) => operation switch
    {
        "create-instance" => service.CreateInstanceAsync(
            Guid.NewGuid(), new CreatePluginInstanceRequest("acme", "Acme", true, new Dictionary<string, string>()), CancellationToken.None, caller: caller),
        "delete-instance" => service.DeleteInstanceAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None, caller),
        "uninstall-type" => service.UninstallTypeAsync(Guid.NewGuid(), "acme", CancellationToken.None, caller),
        "enable-instance" => service.SetEnabledAsync(Guid.NewGuid(), Guid.NewGuid(), true, CancellationToken.None, caller),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    [Theory]
    [MemberData(nameof(RefusedOperations))]
    public async Task An_actor_is_refused_while_the_switch_is_off(string operation)
    {
        var service = CreateService(Denying(), SwitchedOff);

        var act = () => Run(service, operation, CapabilityCaller.Actor);

        var thrown = await act.Should().ThrowAsync<CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("plugin-install");
        thrown.Which.Setting.Should().Be("Managed:Capabilities:PluginInstall");
    }

    [Theory]
    [MemberData(nameof(RefusedOperations))]
    public async Task An_actor_reaches_the_permission_check_while_the_switch_is_on(string operation)
    {
        var service = CreateService(Denying(), DeploymentCapabilities.All);

        var act = () => Run(service, operation, CapabilityCaller.Actor);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Theory]
    [MemberData(nameof(RefusedOperations))]
    public async Task A_system_caller_passes_the_gate_while_the_switch_is_off(string operation)
    {
        var service = CreateService(Denying(), SwitchedOff);

        var act = () => Run(service, operation, CapabilityCaller.System);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Changing_the_enabled_flag_through_an_instance_update_is_refused_while_the_switch_is_off()
    {
        using var db = InMemoryDb();
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "acme", "Acme", true, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var service = CreateService(Substitute.For<IAuthorizationService>(), SwitchedOff, db);

        var act = () => service.UpdateInstanceAsync(
            Guid.NewGuid(), instanceId, new UpdatePluginInstanceRequest("Acme", false, new Dictionary<string, string>()), CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
    }

    [Fact]
    public async Task An_instance_update_that_keeps_the_enabled_flag_is_not_refused_while_the_switch_is_off()
    {
        using var db = InMemoryDb();
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "acme", "Acme", true, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var service = CreateService(Substitute.For<IAuthorizationService>(), SwitchedOff, db);

        var act = () => service.UpdateInstanceAsync(
            Guid.NewGuid(), instanceId, new UpdatePluginInstanceRequest("Renamed", true, new Dictionary<string, string>()), CancellationToken.None);

        var thrown = await Record.ExceptionAsync(act);
        thrown.Should().NotBeOfType<CapabilitySwitchedOffException>();
    }

    private static ReeveDbContext InMemoryDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static PluginManagementService CreateService(IAuthorizationService authorizationService, IDeploymentCapabilities capabilities, ReeveDbContext? database = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var db = database ?? new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);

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
                DataProtectionProvider.Create(nameof(PluginInstallSwitchTests)),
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
            capabilities: capabilities, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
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
