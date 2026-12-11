using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PooledStartIntegrationTests : PluginInstanceManagerExitTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string FixtureName = "PluginForPool/PluginForPool";
    private const string InstalledVersion = "1.0.0";
    private const string StoredSecret = "stored-secret-value";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledBindings instances = new();
    private readonly PoolHostFakes fakes = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private DefaultPoolSupervisor? supervisor;
    private PoolMetrics? metrics;
    private PoolReplicaDirectory? directory;
    private PluginInstanceManager? first;
    private PluginInstanceManager? second;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var manager in new[] { first, second }.OfType<PluginInstanceManager>())
            {
                await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            }

            if (supervisor is not null)
            {
                await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
            }
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor?.Dispose();
            metrics?.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    [Fact]
    public async Task An_installed_type_is_started_in_the_pool_from_its_manifest_with_its_sensitive_field()
    {
        var probe = NewProbe();
        var firstInstance = AddPoolInstance(probe);
        var secondProbe = NewProbe();
        var secondInstance = AddPoolInstance(secondProbe);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(fakes.Host);
        supervisor = NewSupervisor();
        await supervisor.StartAsync(CancellationToken.None);
        first = NewManager(pooledTypes: NewTypes());

        var started = await first.StartInstanceWithResultAsync(firstInstance, CancellationToken.None).WaitAsync(HangGuard);
        await probe.WaitForLineAsync(StoredSecret);

        started.Should().BeOfType<CallResult.Ok>();
        first.IsInstanceRunning(firstInstance).Should().BeTrue();

        second = NewManager(pooledTypes: NewTypes());
        var secondStarted = await second.StartInstanceWithResultAsync(secondInstance, CancellationToken.None).WaitAsync(HangGuard);
        await secondProbe.WaitForLineAsync(StoredSecret);

        secondStarted.Should().BeOfType<CallResult.Ok>();
    }

    [Fact]
    public async Task A_config_change_restarts_the_instance_in_the_pool_with_the_stored_config()
    {
        var firstProbe = NewProbe();
        var instance = AddPoolInstance(firstProbe);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(fakes.Host);
        supervisor = NewSupervisor();
        await supervisor.StartAsync(CancellationToken.None);
        first = NewManager(pooledTypes: NewTypes());
        RequireOk(await first.StartInstanceWithResultAsync(instance, CancellationToken.None).WaitAsync(HangGuard));
        await firstProbe.WaitForLineAsync("creating");
        var secondProbe = NewProbe();
        await ReplaceConfigAsync(instance, secondProbe);

        await first.RestartInstanceAsync(instance, CancellationToken.None).WaitAsync(HangGuard);

        await secondProbe.WaitForLineAsync("creating");
        await secondProbe.WaitForLineAsync(StoredSecret);
        firstProbe.Lines().Should().ContainInOrder("creating", "stopped", "disposed");
        first.IsInstanceRunning(instance).Should().BeTrue();
        instances.InstancesBoundTo((await directory!.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard)).ReplicaId).Should().Equal(instance);
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The integration rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private Guid AddPoolInstance(ProbeFile probe)
    {
        if (!_db.PluginInstallations.Any(installation => installation.PluginTypeId == FixtureTypeId))
        {
            Install(InstalledVersion, FixtureName, FixtureTypeId);
            _db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), FixtureTypeId, InstalledVersion, Guid.NewGuid(), DateTimeOffset.UtcNow));
        }

        var id = Guid.NewGuid();
        _db.PluginInstances.Add(new PluginInstance(id, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["echo"] = "token",
            ["token"] = "enc:" + protector.Protect(StoredSecret),
        };
        _db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), id.ToString("N"), "settings", System.Text.Json.JsonSerializer.Serialize(config), DateTimeOffset.UtcNow));
        _db.SaveChanges();
        return id;
    }

    private DefaultPoolSupervisor NewSupervisor()
    {
        directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        metrics = new PoolMetrics();
        return new(
            launcher,
            Options.Create(new PluginPoolsOptions
            {
                Default = { HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"), RestartDelay = TimeSpan.FromMilliseconds(100) },
            }),
            TestPoolLaunches.Child(),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            new TestHostApplicationLifetime(),
            directory,
            new PoolSessionHost(
                directory,
                [new BaselineHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance))],
                TimeProvider.System,
                NullLoggerFactory.Instance),
            metrics);
    }

    private static readonly PoolEgressAccess NoGates = NewEgressAccess();

    internal static PoolEgressAccess NewEgressAccess() => NewEgressAccess(Substitute.For<IServiceScopeFactory>(), started: false);

    internal static StartedEgress NewStartedEgress(IServiceScopeFactory scopes) => new(scopes);

    internal sealed class StartedEgress : IAsyncDisposable
    {
        private readonly PoolEgressProxy proxy;

        public StartedEgress(IServiceScopeFactory scopes)
        {
            (Access, proxy) = Build(scopes, started: true);
        }

        public PoolEgressAccess Access { get; }

        public ValueTask DisposeAsync() => proxy.DisposeAsync();
    }

    private static PoolEgressAccess NewEgressAccess(IServiceScopeFactory scopes, bool started) => Build(scopes, started).Access;

    private static (PoolEgressAccess Access, PoolEgressProxy Proxy) Build(IServiceScopeFactory scopes, bool started)
    {
        var options = Options.Create(new SsrfGuardOptions());
        var grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        var guard = new SsrfGuard(options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var proxy = new PoolEgressProxy(
            grants, guard, options, Options.Create(new PluginPoolsOptions()),
            new Reeve.Application.Bootstrap.SafeModeState(false, null), TimeProvider.System, NullLogger<PoolEgressProxy>.Instance);
        if (started)
        {
            proxy.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        return (new PoolEgressAccess(grants, proxy, options, Substitute.For<IPluginGrantStore>(), scopes, TestPoolLaunches.Child()), proxy);
    }

    private async Task ReplaceConfigAsync(Guid instanceId, ProbeFile probe)
    {
        await using var db = TestDbContextFactory.Create(_databaseName, ensureFresh: false);
        var key = instanceId.ToString("N");
        db.IntegrationSettings.RemoveRange(db.IntegrationSettings.Where(setting => setting.IntegrationKey == key));
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["echo"] = "token",
            ["token"] = "enc:" + protector.Protect(StoredSecret),
        };
        db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), key, "settings", System.Text.Json.JsonSerializer.Serialize(config), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private PooledPluginTypes NewTypes(IPoolReplicas? replicas = null)
    {
        var activeReplicas = replicas ?? directory!;
        var calls = new PoolCalls(() => activeReplicas, TestPoolLaunches.Child());
        var hashes = new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance);
        var factories = new PooledPluginFactories(
            Reeve.Tests.Shared.InertTypeVerification.Instance,
            hashes,
            Reeve.Tests.Shared.InertFileOffers.Instance,
            activeReplicas,
            new Reeve.Tests.Shared.FixedPoolAssignments(),
            calls,
            instances,
            TimeProvider.System,
            NoGates,
            NullLoggerFactory.Instance,
            Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()),
            new PooledCallBudgets(Options.Create(new Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions()), Options.Create(new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions())),
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var loader = new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, scopes, Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()),
            Reeve.Application.Versioning.HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(scopes));
        var registry = new PluginRegistry(
            new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(),
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
        return new PooledPluginTypes(
            registry,
            new Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue(
                loader, NullLogger<InstalledPluginFiles>.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, new Reeve.Infrastructure.Plugins.PluginsOptions { PluginsDirectory = _root }),
            factories);
    }

    private static void RequireOk(CallResult result) => result.Should().BeOfType<CallResult.Ok>();
}
