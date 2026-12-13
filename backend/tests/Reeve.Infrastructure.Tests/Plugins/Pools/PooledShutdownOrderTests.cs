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
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins.Pools.External;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledShutdownOrderTests : PooledManagerTestBase, IAsyncLifetime
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private PooledBindings instances = new();
    private readonly PoolHostFakes fakes = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private readonly Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig partsRig = new();
    private PoolHostContainer? container;
    private DefaultPoolSupervisor? supervisor;
    private PoolReplicaDirectory? directory;
    private PoolMetrics? metrics;
    private IHost? host;
    private ProbeFile? probe;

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
            try
            {
                if (container is null)
                {
                    supervisor?.Dispose();
                    metrics?.Dispose();
                }
                else
                {
                    await container.DisposeAsync();
                }
            }
            finally
            {
                partsRig.Dispose();
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task Stopping_the_host_stops_pooled_instances_before_the_pool_exits_and_restarts_nothing()
    {
        var (replica, manager, spy) = await StartRigAsync();
        var runningWhenLost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => runningWhenLost.TrySetResult(manager.IsInstanceRunning(_instanceId)));
        var pool = launcher.Launched.Should().ContainSingle().Subject;

        await host!.StopAsync(CancellationToken.None);

        (await runningWhenLost.Task.WaitAsync(HangGuard)).Should().BeFalse("the instance is stopped before the pool is shut down");
        probe!.Lines().Should().ContainInOrder("stopped", "disposed");
        (await pool.Exited.WaitAsync(HangGuard)).Should().Be(0);
        await spy.DidNotReceiveWithAnyArgs().RestartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task Stopping_the_host_asks_a_pool_that_connects_to_shut_down_then_stops_its_instances_before_its_Lost_and_the_pool_exits_with_zero()
    {
        var lifetime = new TestHostApplicationLifetime();
        container = PoolHostContainer.Build(new PoolHostContainerOptions { PluginsDirectory = _root, Lifetime = lifetime, HostStartsServices = true });
        probe = new ProbeFile();
        probes.Add(probe);
        InstallPoolFixture();
        SetConfig(("probe", probe.Path));
        HostServicesAre(fakes.Host);
        directory = container.PoolDirectory;
        supervisor = container.Supervisor;
        instances = container.Bindings;
        var manager = NewManager(pooledTypes: container.Types);
        var spy = Substitute.For<IPluginInstanceManager>();
        var askedWhenInstancesStop = false;
        spy.StopAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            askedWhenInstancesStop = lifetime.ApplicationStopping.IsCancellationRequested;
            return manager.StopAllAsync(call.Arg<CancellationToken>());
        });
        host = new HostBuilder().ConfigureServices(services => Register(services, spy)).Build();
        await host.StartAsync().WaitAsync(HangGuard);
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(lifetime.StopApplication);
        await container.StartAsync();
        var replica = await container.ReplicaAsync();
        var process = container.ConnectedProcess!;
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {process.ProcessId}");
        var runningWhenLost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => runningWhenLost.TrySetResult(manager.IsInstanceRunning(_instanceId)));

        await host.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        (await runningWhenLost.Task.WaitAsync(HangGuard)).Should().BeFalse("the instances are stopped before the pool's replica is lost");
        askedWhenInstancesStop.Should().BeTrue("the pool is asked to shut down when the host begins to stop, before the instances are stopped");
        (await process.ExitCodeAsync()).Should().Be(0);
        probe.Lines().Should().ContainInOrder("stopped", "disposed");
        process.ErrorText.Should().Contain("The backend asked the pool default to shut down");
        await spy.DidNotReceiveWithAnyArgs().RestartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task The_external_sessions_stop_after_the_plugin_instances_and_before_the_supervisor()
    {
        var external = new TaskCompletionSource<(bool InstancesStopped, bool DefaultLost)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var instancesStopped = false;
        var (replica, manager, spy) = await StartRigAsync(onStopAll: () => instancesStopped = true);
        var sessions = host!.Services.GetRequiredService<ExternalPoolSessions>();
        await using var streams = new Reeve.PluginHost.Protocol.Tests.DuplexStreams();
        var accept = sessions.AcceptAsync("garage", TestPoolTokenHashes.Hash, sessions.CloseStamp("garage"), new Reeve.Infrastructure.Tests.Plugins.Pools.External.DuplexStream(streams.AInput, streams.AOutput), CancellationToken.None, TestPoolTokenHashes.Current);
        await Reeve.PluginHost.Protocol.Handshake.PoolHandshake.SendHelloAsync(
            streams.BInput,
            streams.BOutput,
            new Reeve.PluginHost.Protocol.Messages.PoolHello(Reeve.PluginHost.Protocol.PoolBuild.Current, "garage", Guid.NewGuid(), 4242),
            TimeProvider.System,
            CancellationToken.None).WaitAsync(HangGuard);
        var garage = await directory!.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        await using var registration = garage.Lost.Register(() => external.TrySetResult((instancesStopped, replica.Lost.IsCancellationRequested)));

        await host.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        await accept.WaitAsync(HangGuard);

        var seen = await external.Task.WaitAsync(HangGuard);
        seen.InstancesStopped.Should().BeTrue("the external sessions stop after the plugin instances");
        seen.DefaultLost.Should().BeFalse("the external sessions stop before the supervisor");
        replica.Lost.IsCancellationRequested.Should().BeTrue();
        await spy.DidNotReceiveWithAnyArgs().RestartInstanceWithResultAsync(default, default);
    }

    private async Task<(PoolReplica Replica, PluginInstanceManager Manager, IPluginInstanceManager Spy)> StartRigAsync(Action? onStopAll = null)
    {
        probe = new ProbeFile();
        probes.Add(probe);
        InstallPoolFixture();
        SetConfig(("probe", probe.Path));
        HostServicesAre(fakes.Host);
        directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        metrics = new PoolMetrics();
        supervisor = new DefaultPoolSupervisor(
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
        var types = PooledFactories.TypesOver(
            directory, new PoolCalls(() => directory, TestPoolLaunches.Child()), instances, TimeProvider.System, options: new PluginsOptions { PluginsDirectory = _root });
        var manager = NewManager(pooledTypes: types);
        var spy = Substitute.For<IPluginInstanceManager>();
        spy.StopAllAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await manager.StopAllAsync(call.Arg<CancellationToken>());
            onStopAll?.Invoke();
        });
        host = new HostBuilder().ConfigureServices(services => Register(services, spy)).Build();
        await host.StartAsync();
        var replica = await directory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replica.ReplicaId, fakes.Host));
        return (replica, manager, spy);
    }

    private void Register(IServiceCollection services, IPluginInstanceManager manager)
    {
        var scopes = EmptyInstallRecords.Scopes();
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        services.AddLogging();
        services.AddSingleton(supervisor!);
        services.AddSingleton<IPoolReplicas>(directory!);
        services.AddSingleton<IPoolPublications>(directory!);
        services.AddSingleton(metrics ?? container!.Services.GetRequiredService<PoolMetrics>());
        if (container is null)
        {
            services.AddSingleton(TestPoolLaunches.Child());
            services.AddSingleton(new PoolSessionHost(directory!, [], TimeProvider.System, NullLoggerFactory.Instance));
            services.AddSingleton(TestHostSlots.Over(new FakeSlots(TimeProvider.System), TimeProvider.System, new PluginPoolsOptions()));
            services.AddSingleton<ExternalPoolSessions>();
        }
        else
        {
            services.AddSingleton(container.Services.GetRequiredService<PoolLaunches>());
            services.AddSingleton(container.Services.GetRequiredService<PoolSessionHost>());
            services.AddSingleton(container.Services.GetRequiredService<ExternalPoolSessions>());
        }

        services.AddSingleton<IExternalPoolSessions>(sp => sp.GetRequiredService<ExternalPoolSessions>());
        services.AddSingleton(instances);
        services.AddSingleton(manager);
        services.AddSingleton(Substitute.For<IWaitingInstanceStarts>());
        services.AddSingleton(Substitute.For<IPoolLossOutage>());
        services.AddSingleton(Substitute.For<IPoolAssignments>());
        services.AddSingleton(_records);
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
        services.AddSingleton(partsRig.Registrar());
        services.AddPluginPoolHostedServices();
    }
}
