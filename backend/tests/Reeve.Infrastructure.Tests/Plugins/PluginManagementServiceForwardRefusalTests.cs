using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManagementServiceForwardRefusalTests : IDisposable
{
    private const string ModelOnly = "Host=model-only;Database=model-only";

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly IInputPlugin input = Substitute.For<IInputPlugin>();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public PluginManagementServiceForwardRefusalTests()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Resync Test", true, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        instances.GetInputPlugin(instanceId).Returns(input);
    }

    public void Dispose() => db.Dispose();

    public static TheoryData<string> NothingRan => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(NothingRan))]
    public async Task A_resync_the_host_did_not_run_is_refused_with_the_forward_code(string code)
    {
        input.TriggerResyncAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new PooledPluginCallException(code, "nothing ran"));

        var thrown = await FluentActions
            .Awaiting(() => CreateService().TriggerResyncAsync(Guid.NewGuid(), instanceId, CancellationToken.None))
            .Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        (thrown.Which.ErrorCode, thrown.Which.Message).Should().Be((code, "nothing ran"));
    }

    [Fact]
    public async Task A_resync_whose_forward_failed_keeps_the_failure_a_local_pool_call_failure_would_be()
    {
        input.TriggerResyncAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new PooledPluginCallException("forward_failed", "the relay failed"));

        await FluentActions
            .Awaiting(() => CreateService().TriggerResyncAsync(Guid.NewGuid(), instanceId, CancellationToken.None))
            .Should().ThrowAsync<PooledPluginCallException>();
    }

    [Fact]
    public async Task A_resync_whose_forward_is_not_confirmed_keeps_the_timeout_a_local_pool_call_would_give()
    {
        input.TriggerResyncAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("forward unconfirmed"));

        await FluentActions
            .Awaiting(() => CreateService().TriggerResyncAsync(Guid.NewGuid(), instanceId, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
    }

    private PluginManagementService CreateService()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);

        return new PluginManagementService(
            db,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            instances,
            Substitute.For<IPluginAssemblyChangeStore>(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db,
                DataProtectionProvider.Create(nameof(PluginManagementServiceForwardRefusalTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new WorkloadsDbContext(
                new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(ModelOnly).Options, new WorkloadsStoreOptions()),
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new PluginTypeActivationGate(),
            artifactStore: Substitute.For<IPluginArtifactStore>(),
            distributedLockProvider: Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(instances),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
