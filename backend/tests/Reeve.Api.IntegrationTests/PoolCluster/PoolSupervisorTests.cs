using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolSupervisorTests : IClassFixture<PoolClusterHost>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly PoolClusterJson Json = PoolClusterJson.Default;

    private readonly PoolClusterRig rig;

    public PoolSupervisorTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
        rig.Host.Services.WaitUntilServingAsync().GetAwaiter().GetResult();
    }

    private IServiceProvider Services => rig.Host.Services;

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(long generation, params Guid[] instances) =>
        new(generation, [.. instances.Select(id => new DesiredInstance(id, Build(generation)))]);

    [Fact]
    public async Task A_describe_whose_files_are_to_come_from_a_replica_that_is_not_registered_with_the_pool_fails_instead_of_falling_back_to_another_replica()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        var connected = await ConnectedAsync(pool.Id);
        using var guard = new CancellationTokenSource(HangGuard);
        await Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
        var supervisor = connected.Client.GetGrain<IPoolSupervisorGrain>(pool.Id);

        var answer = await supervisor.Describe(new TypeDescribe("fixture.plugin", "Fixture.dll", new string('a', 64), "replica-that-never-registered")).WaitAsync(HangGuard);

        var fault = answer.Should().BeOfType<CallResult.Failed>().Which.Fault;
        fault.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        fault.Message.Should().Contain("No backend replica that can take the call is reachable");
    }

    [Fact]
    public async Task An_instance_the_backend_does_not_know_is_refused_by_the_spec_it_pulls_for_good_or_until_the_backend_catches_up_and_the_supervisor_stores_its_set_through_the_backend()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        var connected = await ConnectedAsync(pool.Id);
        using var guard = new CancellationTokenSource(HangGuard);
        await Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
        var supervisor = connected.Client.GetGrain<IPoolSupervisorGrain>(pool.Id);
        var unknown = Guid.NewGuid();

        await supervisor.Ensure(Set(3, unknown)).WaitAsync(HangGuard);
        var answer = await supervisor.Operate(unknown, new InstanceOperation.Start(), 3).WaitAsync(HangGuard);
        var observed = await supervisor.Ensure(Set(3, unknown)).WaitAsync(HangGuard);

        answer.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().BeOneOf(InstanceFaults.NotStartable, InstanceFaults.SpecUnavailable);
        observed.Instances.Should().ContainSingle().Which.State.Should().BeOfType<InstanceState.Failed>();
        var stored = await ReadStoredAsync(pool, supervisor);
        Encoding.UTF8.GetString(stored).Should().Contain(unknown.ToString()).And.Contain("\"Generation\":3");
    }

    [Fact]
    public async Task A_lagging_replica_sending_an_older_set_after_a_newer_one_changes_nothing_in_a_real_pool_silo()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        var connected = await ConnectedAsync(pool.Id);
        using var guard = new CancellationTokenSource(HangGuard);
        await Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
        var supervisor = connected.Client.GetGrain<IPoolSupervisorGrain>(pool.Id);
        var newer = Guid.NewGuid();
        var older = Guid.NewGuid();
        await supervisor.Ensure(Set(5, newer)).WaitAsync(HangGuard);

        var observed = await supervisor.Ensure(Set(4, older)).WaitAsync(HangGuard);

        observed.Generation.Should().Be(5);
        observed.Instances.Select(instance => instance.InstanceId).Should().Equal(newer);
    }

    private static async Task<byte[]> ReadStoredAsync(PoolClusterRig.Pool pool, IAddressable supervisor)
    {
        var reply = await pool.Backend.PostAsync(
            PoolClusterRoutes.StorageRead,
            new GrainStateKey("supervisor", supervisor.GetGrainId().ToString()),
            Json.GrainStateKey,
            CancellationToken.None).WaitAsync(HangGuard);
        return reply.Read(Json.GrainStateRead).State ?? [];
    }

    private IPoolClients Clients => Services.GetRequiredService<IPoolClients>();

    private async Task<PoolClientResult.Connected> ConnectedAsync(string poolId)
    {
        using var timeout = new CancellationTokenSource(HangGuard);
        while (Clients.For(poolId) is not PoolClientResult.Connected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }

        return (PoolClientResult.Connected)Clients.For(poolId);
    }

    private static (int Silo, int Gateway) FreePortPair()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }

    private static async Task<StartedSilo> StartSiloAsync(PoolClusterRig.Pool pool)
    {
        var identity = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var (siloPort, gatewayPort) = FreePortPair();
        var endpoints = new PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null);
        var files = PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-envelope-" + Guid.NewGuid().ToString("N")));
        files.Prepare();
        var plan = new PoolSiloPlan(identity, pool.Backend, endpoints, new PoolAdvertisementChoice.Advertised(IPAddress.Loopback, siloPort, gatewayPort), PoolBuild.Current, files);
        var silo = await PoolSilo.StartAsync(plan, new NoLogs(), CancellationToken.None).WaitAsync(HangGuard);
        return new StartedSilo(silo);
    }

    private sealed record StartedSilo(PoolSilo Silo) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Silo.DisposeAsync();
    }

    private sealed class NoLogs : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
