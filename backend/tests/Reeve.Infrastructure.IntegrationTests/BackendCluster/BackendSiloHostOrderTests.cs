using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendSiloHostOrderTests : IAsyncLifetime
{
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(0);

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task The_silo_is_active_before_a_service_registered_earlier_starts_and_stops_after_it()
    {
        using var host = ProductionHost();
        var witness = host.Services.GetRequiredService<Witness>();

        await host.StartAsync();
        var active = await cluster.ActiveSiloNamesAsync();
        await host.StopAsync();

        witness.HostsAtStart.Should().Be(1);
        witness.HostsAtStop.Should().Be(1);
        active.Should().Equal("backend/2.0.0/replica-a");
        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_whose_start_fails_after_the_silo_joined_leaves_the_cluster_when_it_is_disposed()
    {
        var host = ProductionHost(services => services.AddHostedService<FailingService>());

        var start = () => host.StartAsync();
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("the service cannot start");
        (await cluster.ActiveSiloNamesAsync()).Should().HaveCount(1);
        await ((IAsyncDisposable)host).DisposeAsync();

        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_caller_that_stops_the_silo_waits_until_it_has_left_the_cluster()
    {
        var departure = new HeldDeparture();
        using var host = ProductionHost(services => services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(departure))));
        await host.StartAsync();
        var siloHost = host.Services.GetServices<IHostedService>().OfType<BackendSiloHost>().Single();

        var stop = host.StopAsync();
        await departure.Reached;
        var secondStop = siloHost.StoppedAsync(CancellationToken.None);
        var disposal = siloHost.DisposeAsync().AsTask();
        var returnedEarly = secondStop.IsCompleted || disposal.IsCompleted;
        departure.Release();
        await Task.WhenAll(stop, secondStop, disposal);

        returnedEarly.Should().BeFalse();
        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_work_of_the_silo_is_drained_before_a_hosted_service_stops()
    {
        var drain = new HeldDrain();
        using var host = ProductionHost(services => services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<ISiloDrain>(drain))));
        var witness = host.Services.GetRequiredService<Witness>();
        await host.StartAsync();

        var stop = host.StopAsync();
        await drain.Reached;
        var serviceStopped = witness.Stopped;
        drain.Release();
        await stop;

        serviceStopped.Should().BeFalse();
        witness.Stopped.Should().BeTrue();
    }

    [Fact]
    public async Task Two_stops_of_the_host_at_the_same_time_drain_the_silo_once_and_both_wait_for_it()
    {
        var drain = new HeldDrain();
        using var host = ProductionHost(services => services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<ISiloDrain>(drain))));
        var siloHost = host.Services.GetServices<IHostedService>().OfType<BackendSiloHost>().Single();
        await host.StartAsync();

        var first = siloHost.StoppingAsync(CancellationToken.None);
        var second = siloHost.StoppingAsync(CancellationToken.None);
        await drain.Reached;
        var endedEarly = first.IsCompleted || second.IsCompleted;
        drain.Release();
        await Task.WhenAll(first, second);
        await host.StopAsync();

        endedEarly.Should().BeFalse();
        drain.Calls.Should().Be(1);
    }

    [Fact]
    public async Task The_work_after_the_silo_runs_when_it_has_left_the_cluster_and_a_failing_one_does_not_fail_the_stop()
    {
        var afterwards = new WorkAfterTheSilo(cluster);
        using var host = ProductionHost(services =>
        {
            services.AddSingleton<IAfterSiloStop>(new FailingWorkAfterTheSilo());
            services.AddSingleton<IAfterSiloStop>(afterwards);
        });
        await host.StartAsync();

        await host.StopAsync();

        afterwards.ActiveSilosWhenRun.Should().BeEmpty();
    }

    private IHost ProductionHost(Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ReplicaIdResolver.EnvironmentKey] = "replica-a",
            [BackendClusterOptions.AdvertisedAddressSetting] = "127.0.0.1",
            [BackendClusterOptions.SiloPortSetting] = SiloPorts.NextSetting(),
        });
        var version = Substitute.For<IAppVersionProvider>();
        version.InformationalVersion.Returns("2.0.0");
        builder.Services.AddSingleton(version);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(cluster.Authority);
        builder.Services.Configure<OrleansDatabaseOptions>(options => options.ConnectionString = cluster.StoreConnectionString);
        builder.Services.AddSingleton<Witness>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Witness>());
        builder.Services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<IFatalErrorHandler>(new RecordingFatalErrorHandler())));
        builder.Services.AddBackendSilo(builder.Configuration);
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private sealed class Witness(IBackendCluster backend) : IHostedService
    {
        public int HostsAtStart { get; private set; }

        public int HostsAtStop { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken) => HostsAtStart = await CountAsync();

        public bool Stopped { get; private set; }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;
            HostsAtStop = await CountAsync();
        }

        private async Task<int> CountAsync() =>
            (await backend.Grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true)).Count;
    }

    private sealed class HeldDeparture : ILifecycleParticipant<ISiloLifecycle>
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => reached.Task;

        public void Release() => released.TrySetResult();

        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(nameof(HeldDeparture), ServiceLifecycleStage.Last, _ => Task.CompletedTask, HoldAsync);

        private Task HoldAsync(CancellationToken cancellationToken)
        {
            reached.TrySetResult();
            return released.Task;
        }
    }

    private sealed class HeldDrain : ISiloDrain
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int calls;

        public Task Reached => reached.Task;

        public int Calls => calls;

        public void Release() => released.TrySetResult();

        public Task DrainAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            reached.TrySetResult();
            return released.Task;
        }
    }

    private sealed class WorkAfterTheSilo(BackendTestCluster cluster) : IAfterSiloStop
    {
        public IReadOnlyList<string>? ActiveSilosWhenRun { get; private set; }

        public async Task AfterSiloStopAsync(CancellationToken cancellationToken) =>
            ActiveSilosWhenRun = await cluster.ActiveSiloNamesAsync();
    }

    private sealed class FailingWorkAfterTheSilo : IAfterSiloStop
    {
        public Task AfterSiloStopAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("the work cannot run");
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("the service cannot start");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
