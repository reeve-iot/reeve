using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledShutdownOrderTests : PooledManagerTestBase, IAsyncLifetime
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledBindings instances = new();
    private readonly PoolHostFakes fakes = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private readonly Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig partsRig = new();
    private DefaultPoolSupervisor? supervisor;
    private IHost? host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (host is not null)
            {
                try
                {
                    await host.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"The shutdown order rig waited {HangGuard.TotalSeconds:0} s for the host to stop.");
                }

                host.Dispose();
            }
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor?.Dispose();
            partsRig.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    [Fact]
    public async Task Stopping_the_host_stops_pooled_instances_before_the_pool_exits_and_restarts_nothing()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        InstallPoolFixture();
        SetConfig(("probe", probe.Path));
        HostServicesAre(fakes.Host);
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions
            {
                Default = { HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"), RestartDelay = TimeSpan.FromMilliseconds(100) },
            }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [new BaselineHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance))],
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(), supervisor, new PoolCalls(() => supervisor), instances, TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [PooledRig.FixtureTypeId] } }),
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));
        var manager = NewManager(pooledTypes: types);
        var spy = Substitute.For<IPluginInstanceManager>();
        spy.StopAllAsync(Arg.Any<CancellationToken>()).Returns(call => manager.StopAllAsync(call.Arg<CancellationToken>()));
        host = new HostBuilder().ConfigureServices(services => Register(services, spy)).Build();
        await host.StartAsync();
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replica.ReplicaId, fakes.Host));
        var runningWhenLost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => runningWhenLost.TrySetResult(manager.IsInstanceRunning(_instanceId)));
        var pool = launcher.Launched.Should().ContainSingle().Subject;

        await host.StopAsync(CancellationToken.None);

        (await runningWhenLost.Task.WaitAsync(HangGuard)).Should().BeFalse("the instance is stopped before the pool is shut down");
        probe.Lines().Should().ContainInOrder("stopped", "disposed");
        (await pool.Exited.WaitAsync(HangGuard)).Should().Be(0);
        await spy.DidNotReceiveWithAnyArgs().RestartInstanceWithResultAsync(default, default);
    }

    private void Register(IServiceCollection services, IPluginInstanceManager manager)
    {
        var scopes = EmptyInstallRecords.Scopes();
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        services.AddLogging();
        services.AddSingleton(supervisor!);
        services.AddSingleton<IPoolReplicas>(supervisor!);
        services.AddSingleton(instances);
        services.AddSingleton(manager);
        services.AddSingleton(Registry);
        services.AddSingleton(new WasmBootRegistrationActivator(
            Substitute.For<IWasmRegistrar>(), Registry, options, NullLogger<WasmBootRegistrationActivator>.Instance, scopes, _records));
        services.AddSingleton(new PluginArtifactBootReconciler(
            scopes, Substitute.For<IPluginArtifactRePull>(), NullLogger<PluginArtifactBootReconciler>.Instance));
        services.AddSingleton(new PluginOrphanArtifactBootReporter(
            new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords(), options, NullLogger<PluginOrphanArtifactBootReporter>.Instance));
        services.AddSingleton(scopes);
        services.AddSingleton(Substitute.For<IPluginInstanceRowStore>());
        services.AddSingleton<ISafeModeState>(new SafeModeState(false, null));
        services.AddSingleton(new PluginStartupState());
        services.AddSingleton<IReplicaPhase>(new FakePhase(ReplicaPhase.Loading));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new PluginLoadResult(
            PluginBootFactories.None, new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), [], [], [], new HashSet<string>()));
        services.AddSingleton(partsRig.Registrar());
        services.AddPluginPoolHostedServices();
    }
}
