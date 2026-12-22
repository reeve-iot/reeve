using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClientTests : IClassFixture<PoolClusterHost>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RedialGuard = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(1);

    private const int Losses = 4;

    private const int Probes = 16;

    private readonly ReeveApiFactory factory;

    private readonly PoolClusterRig rig;

    public PoolClientTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
        rig.Host.Services.WaitUntilServingAsync().GetAwaiter().GetResult();
    }

    private IPoolClients Clients => rig.Host.Services.GetRequiredService<IPoolClients>();

    private IReadOnlyList<PoolClientFaultStatus> Faults => rig.Host.Services.GetRequiredService<IPoolClientFaultSource>().Current();

    private string Replica => rig.Host.Services.GetRequiredService<IReplicaIdentity>().ReplicaId;

    [Fact]
    public async Task A_backend_replica_connects_its_client_to_the_silo_of_a_pool_and_calls_a_grain_over_mtls()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool, PoolBuild.Current);

        var connected = await ConnectedAsync(pool.Id);

        (await connected.Client.GetGrain<IPoolSiloProbeGrain>("probe").Answer("lamp").WaitAsync(HangGuard)).Should().Be("answered lamp");
        Faults.Should().NotContain(fault => fault.PoolId == pool.Id);
    }

    [Fact]
    public async Task A_pool_without_a_silo_is_reported_as_having_no_gateway_by_this_replica_and_the_report_clears_once_the_silo_runs()
    {
        var pool = await rig.DeployAsync();

        await EventuallyAsync(() => Faults.Any(fault => fault.PoolId == pool.Id && fault.Kind == PoolClientFaultKind.NoGateway));
        var fault = Faults.Single(item => item.PoolId == pool.Id);
        PoolClientFaultText.Sentences(Replica, fault).Should().Equal($"Replica {Replica} finds no active gateway of pool '{pool.Id}'.");
        Clients.For(pool.Id).Should().BeOfType<PoolClientResult.NotConnected>();

        await using var silo = await StartSiloAsync(pool, PoolBuild.Current);
        await ConnectedAsync(pool.Id);

        Faults.Should().NotContain(item => item.PoolId == pool.Id);
    }

    [Fact]
    public async Task A_silo_still_on_a_rotated_out_token_is_reported_as_a_refused_certificate_by_this_replica()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool, PoolBuild.Current);
        await ConnectedAsync(pool.Id);

        await rig.RotateTokenAsync(pool.Id);

        await EventuallyAsync(() => Faults.Any(fault => fault.PoolId == pool.Id && fault.Kind == PoolClientFaultKind.CertificateRefused));
        var fault = Faults.Single(item => item.PoolId == pool.Id);
        PoolClientFaultText.Sentences(Replica, fault).Should().Equal(
            $"Replica {Replica} refuses the certificate of a silo of pool '{pool.Id}': StaleToken (subject pool:{pool.Id}).");
    }

    [Fact]
    public async Task A_silo_of_another_build_is_connected_like_any_other_and_raises_no_fault_while_the_mismatch_is_young()
    {
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool, "0.0.0+other");

        var connected = await ConnectedAsync(pool.Id);

        connected.Client.Should().NotBeNull();
        Faults.Should().NotContain(fault => fault.PoolId == pool.Id);
    }

    [Fact]
    public async Task After_a_token_rotation_the_client_is_rebuilt_and_connects_to_a_silo_started_with_the_new_token()
    {
        var pool = await rig.DeployAsync();
        await EventuallyAsync(() => Clients.For(pool.Id) is PoolClientResult.NotConnected);

        var rotated = rig.ClientFor(pool.Id, await rig.RotateTokenAsync(pool.Id));
        await using var silo = await StartSiloAsync(rotated, PoolBuild.Current);

        var connected = await ConnectedAsync(pool.Id);
        (await connected.Client.GetGrain<IPoolSiloProbeGrain>("probe").Answer("rotated").WaitAsync(HangGuard)).Should().Be("answered rotated");
    }

    [Fact]
    public async Task A_silo_replaced_by_a_new_one_on_the_same_address_is_dialled_again_by_the_client_without_a_call_of_its_own()
    {
        var pool = await rig.DeployAsync();
        var ports = FreePortPair();
        var first = await StartSiloAsync(pool, PoolBuild.Current, ports);
        await ConnectedAsync(pool.Id);
        using (var guard = new CancellationTokenSource(HangGuard))
        {
            await rig.Host.Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
        }

        await first.DisposeAsync();
        await EventuallyAsync(() => Clients.For(pool.Id) is not PoolClientResult.Connected);
        await using var second = await StartSiloAsync(pool, PoolBuild.Current, ports);

        await EventuallyAsync(() => Clients.For(pool.Id) is PoolClientResult.Connected, RedialGuard);
        var connected = (PoolClientResult.Connected)Clients.For(pool.Id);
        (await connected.Client.GetGrain<IPoolSiloProbeGrain>("probe").Answer("replaced").WaitAsync(HangGuard)).Should().Be("answered replaced");
    }

    [Fact]
    public async Task A_client_polling_the_gateway_without_pause_connects_again_after_every_loss_of_its_silo_within_the_redial_guard()
    {
        await using var host = PoolClusterRig.WithPermits(factory, PoolClusterRig.RoomyPermits, services => services.AddSingleton(PoolClientSettings.Default with
        {
            RetryDelay = TimeSpan.FromMilliseconds(250),
            MaxRetryDelay = TimeSpan.FromMilliseconds(250),
            GatewayRefresh = TimeSpan.FromMilliseconds(1),
            ResponseTimeout = TimeSpan.FromSeconds(2),
        }));
        await host.Services.WaitUntilServingAsync();
        var polling = new PoolClusterRig(factory, () => host);
        var clients = host.Services.GetRequiredService<IPoolClients>();
        var pool = await polling.DeployAsync();
        var silo = await StartSiloAsync(pool, PoolBuild.Current);
        try
        {
            await EventuallyAsync(() => clients.For(pool.Id) is PoolClientResult.Connected);
            for (var loss = 0; loss < Losses; loss++)
            {
                await silo.DisposeAsync();
                await EventuallyAsync(() => clients.For(pool.Id) is not PoolClientResult.Connected);
                silo = await StartSiloAsync(pool, PoolBuild.Current);

                await EventuallyAsync(() => clients.For(pool.Id) is PoolClientResult.Connected, RedialGuard);
            }
        }
        finally
        {
            await silo.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_replica_that_falls_silent_is_voted_out_and_the_calls_of_the_client_move_to_the_other_one()
    {
        await using var host = PoolClusterRig.WithPermits(factory, PoolClusterRig.RoomyPermits, services => services.AddSingleton(PoolClientSettings.Default));
        await host.Services.WaitUntilServingAsync();
        var clients = host.Services.GetRequiredService<IPoolClients>();
        var production = new PoolClusterRig(factory, () => host);
        var pool = await production.DeployAsync();
        await using var link = new SilencedLink();
        await using var healthy = await StartSiloAsync(pool, PoolBuild.Current, FreePortPair(), ports => (link.Forward(ports.Silo), ports.Gateway));
        using var http = host.CreateDefaultClient(link.Backend);
        var cut = pool with { Backend = new PoolBackendClient(http, http.BaseAddress!, pool.Token, pool.Exits.Add) };
        await using var silent = await StartSiloAsync(cut, PoolBuild.Current, FreePortPair(), ports => (link.Forward(ports.Silo), link.Forward(ports.Gateway)));
        await EventuallyAsync(() => clients.For(pool.Id) is PoolClientResult.Connected);
        var client = ((PoolClientResult.Connected)clients.For(pool.Id)).Client;
        await EventuallyAsync(async () => await AnswersOfAsync(client, "before") == Probes && link.Carried);

        link.Silence();

        await EventuallyAsync(async () => (await pool.Membership.ReadAll()).Members.Any(member => member.Item1.Status == SiloStatus.Dead));
        await EventuallyAsync(async () => await AnswersOfAsync(client, Guid.NewGuid().ToString("N")) == Probes);
    }

    [Fact]
    public async Task A_deleted_pool_loses_its_client()
    {
        var pool = await rig.DeployAsync();
        await EventuallyAsync(() => Clients.For(pool.Id) is PoolClientResult.NotConnected);

        await rig.DeleteAsync(pool.Id);

        await EventuallyAsync(() => Clients.For(pool.Id) is PoolClientResult.Unknown);
    }

    private static async Task EventuallyAsync(Func<bool> condition, TimeSpan? guard = null)
    {
        using var timeout = new CancellationTokenSource(guard ?? HangGuard);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(HangGuard);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private static async Task<int> AnswersOfAsync(IClusterClient client, string round)
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, Probes).Select(async index =>
        {
            try
            {
                return await client.GetGrain<IPoolSiloProbeGrain>($"{round}-{index}").Answer("lamp").WaitAsync(ProbeLimit) == "answered lamp";
            }
            catch (Exception exception) when (exception is TimeoutException or OrleansException)
            {
                return false;
            }
        }));
        return answers.Count(answered => answered);
    }

    private async Task<PoolClientResult.Connected> ConnectedAsync(string poolId)
    {
        await EventuallyAsync(() => Clients.For(poolId) is PoolClientResult.Connected);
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

    private static Task<StartedSilo> StartSiloAsync(PoolClusterRig.Pool pool, string build) => StartSiloAsync(pool, build, FreePortPair());

    private static async Task<StartedSilo> StartSiloAsync(PoolClusterRig.Pool pool, string build, (int Silo, int Gateway) ports, Func<(int Silo, int Gateway), (int Silo, int Gateway)>? forward = null)
    {
        var identity = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var (siloPort, gatewayPort) = ports;
        var endpoints = new PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null);
        var advertised = forward is null ? ports : forward(ports);
        var plan = new PoolSiloPlan(identity, pool.Backend, endpoints, new PoolAdvertisementChoice.Advertised(IPAddress.Loopback, advertised.Silo, advertised.Gateway), build, PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-silo-" + Guid.NewGuid().ToString("N"))));
        var silo = await PoolSilo.StartAsync(plan, new NoLogs(), CancellationToken.None).WaitAsync(HangGuard);
        return new StartedSilo(silo, gatewayPort);
    }

    private sealed record StartedSilo(PoolSilo Silo, int GatewayPort) : IAsyncDisposable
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
