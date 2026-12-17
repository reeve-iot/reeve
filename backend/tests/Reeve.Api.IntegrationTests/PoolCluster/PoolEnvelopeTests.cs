using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolEnvelopeTests : IClassFixture<PoolClusterHost>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolClusterRig rig;

    public PoolEnvelopeTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
        rig.Host.Services.WaitUntilServingAsync().GetAwaiter().GetResult();
    }

    private IServiceProvider Services => rig.Host.Services;

    [Fact]
    public async Task A_capability_call_of_a_binding_reaches_the_registry_of_a_real_pool_silo_and_comes_back_as_the_fault_the_session_raised()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        await ConnectedAsync(pool.Id);
        var bindings = Services.GetRequiredService<PooledBindings>();
        var instance = Guid.NewGuid();
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", instance, PoolReplicaId.New(), NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        bindings.Bind(binding);
        var caller = Services.GetRequiredService<GrainPoolCallers>().For(pool.Id);

        var health = () => caller.CallAsync(LifecycleTargets.Health, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(HangGuard);
        var unknown = () => caller.CallAsync("plugin.nothing", new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(HangGuard);

        (await health.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.TargetUnknown);
        bindings.Unbind(binding);
    }

    [Fact]
    public async Task A_scope_call_to_a_scope_that_was_never_opened_in_a_real_pool_silo_is_an_unknown_instance()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        await ConnectedAsync(pool.Id);
        var bindings = Services.GetRequiredService<PooledBindings>();
        var binding = new PooledBinding(PooledBindingKind.Type, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        bindings.Bind(binding);
        var caller = Services.GetRequiredService<GrainPoolCallers>().For(pool.Id);

        var call = () => caller.CallAsync("plugin.block.execute", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Binding: binding.BindingId), CancellationToken.None).WaitAsync(HangGuard);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        bindings.Unbind(binding);
    }

    [Fact]
    public async Task The_backend_registers_its_observer_with_the_pool_and_a_host_call_through_it_reaches_the_host_endpoints()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        var connected = await ConnectedAsync(pool.Id);
        await Services.GetRequiredService<PoolObserverRegistrar>().RoundAsync(CancellationToken.None);
        var replica = Services.GetRequiredService<IReplicaIdentity>().ReplicaId;
        var registry = connected.Client.GetGrain<IHostRegistryGrain>(pool.Id);

        var home = await registry.Home(replica).WaitAsync(HangGuard);
        var any = await registry.Any().WaitAsync(HangGuard);

        home.Should().NotBeNull();
        any.Should().NotBeNull();
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new PluginFilesListRequest("fixture.plugin", new string('0', 64)), PoolPluginJson.Default.PluginFilesListRequest);
        var answer = await home!.HostCall(new HostCall(null, PluginFilesTargets.List, payload, TimeSpan.FromSeconds(30), replica), CancellationToken.None).WaitAsync(HangGuard);
        answer.Should().BeOfType<CallResult.Failed>();
    }

    [Fact]
    public async Task A_backend_client_waits_for_a_call_longer_than_the_thirty_seconds_orleans_allows_by_default()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        var connected = await ConnectedAsync(pool.Id);

        var options = connected.Client.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Orleans.Configuration.ClientMessagingOptions>>().Value;

        options.ResponseTimeout.Should().BeGreaterThan(TimeSpan.FromSeconds(30));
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
