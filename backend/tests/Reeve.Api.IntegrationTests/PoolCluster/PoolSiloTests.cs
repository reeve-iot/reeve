using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Hosting;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

public interface IPoolSiloProbeGrain : IGrainWithStringKey
{
    Task<string> Answer(string text);

    Task<string> Silo();
}

public sealed class PoolSiloProbeGrain : Grain, IPoolSiloProbeGrain
{
    public Task<string> Answer(string text) => Task.FromResult("answered " + text);

    public Task<string> Silo() => Task.FromResult(RuntimeIdentity);
}

public interface IPoolSiloRandomGrain : IGrainWithStringKey
{
    Task<string> Silo();
}

[RandomPlacement]
public sealed class PoolSiloRandomGrain : Grain, IPoolSiloRandomGrain
{
    public Task<string> Silo() => Task.FromResult(RuntimeIdentity);
}

public interface IPoolSiloStatefulGrain : IGrainWithStringKey
{
    Task Remember(string text);
}

[GenerateSerializer]
public sealed class PoolSiloProbeState
{
    [Id(0)]
    public string Text { get; set; } = string.Empty;
}

public sealed class PoolSiloStatefulGrain([PersistentState("probe")] IPersistentState<PoolSiloProbeState> state) : Grain, IPoolSiloStatefulGrain
{
    public async Task Remember(string text)
    {
        state.State.Text = text;
        await state.WriteStateAsync();
    }
}

[Collection("IntegrationTests")]
public sealed class PoolSiloTests : IClassFixture<PoolClusterHost>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolClusterRig rig;

    public PoolSiloTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
    }

    [Fact]
    public async Task A_pool_silo_joins_its_cluster_and_serves_a_grain_to_the_backend_certificate_over_mtls()
    {
        await using var pool = await StartAsync();
        using var backend = await BackendClientAsync(pool);

        var grain = backend.Client.GetGrain<IPoolSiloProbeGrain>("probe");

        (await grain.Answer("lamp").WaitAsync(HangGuard)).Should().Be("answered lamp");
        (await grain.Silo()).Should().StartWith($"S127.0.0.1:{pool.SiloPort}:");
        var members = (await pool.Deployed.Membership.ReadAll()).Members.Select(member => member.Item1).ToList();
        var member = members.Should().ContainSingle().Which;
        member.Status.Should().Be(SiloStatus.Active);
        member.SiloAddress.Endpoint.Should().Be(new IPEndPoint(IPAddress.Loopback, pool.SiloPort));
        member.ProxyPort.Should().Be(pool.GatewayPort);
    }

    [Fact]
    public async Task A_grain_with_persistent_state_writes_it_through_the_backend_endpoints()
    {
        await using var pool = await StartAsync();
        using var backend = await BackendClientAsync(pool);
        var grain = backend.Client.GetGrain<IPoolSiloStatefulGrain>("lamp");

        await grain.Remember("lamp-is-on").WaitAsync(HangGuard);

        var read = await pool.Deployed.Backend.PostAsync(PoolClusterRoutes.StorageRead, new GrainStateKey("probe", grain.GetGrainId().ToString()), PoolClusterJson.Default.GrainStateKey, CancellationToken.None);
        var stored = read.Read(PoolClusterJson.Default.GrainStateRead);
        stored.Exists.Should().BeTrue();
        System.Text.Encoding.UTF8.GetString(stored.State!).Should().Contain("lamp-is-on");
    }

    [Fact]
    public async Task A_second_silo_of_the_pool_joins_the_cluster_and_serves_calls_over_the_mtls_of_the_silo_port()
    {
        await using var first = await StartAsync();
        await using var second = await StartAsync(first.Deployed);
        using var backend = await BackendClientAsync(second);

        var served = new List<string>();
        for (var key = 0; key < 40; key++)
        {
            served.Add(await backend.Client.GetGrain<IPoolSiloRandomGrain>("probe-" + key).Silo().WaitAsync(HangGuard));
        }

        served.Should().Contain(silo => silo.StartsWith($"S127.0.0.1:{first.SiloPort}:", StringComparison.Ordinal), "the call crossed the silo port to the first silo");
        (await second.Deployed.Membership.ReadAll()).Members.Should().HaveCount(2).And.OnlyContain(member => member.Item1.Status == SiloStatus.Active);
    }

    [Fact]
    public async Task The_gateway_port_refuses_a_client_without_a_certificate()
    {
        await using var pool = await StartAsync();

        var refused = await RefusedAsync(pool.GatewayPort, certificate: null);

        refused.Should().BeTrue();
    }

    [Fact]
    public async Task The_gateway_port_refuses_a_certificate_of_another_pool_and_says_so_in_the_pool_log()
    {
        await using var pool = await StartAsync();
        var other = await rig.DeployAsync();
        var otherIdentity = await PoolCertificateFetch.FetchAsync(other.Backend, CancellationToken.None);

        var seen = pool.Logs.WaitForAsync(message => message.Contains("gateway port", StringComparison.Ordinal) && message.Contains(PoolCertificateSubjects.ForPool(other.Id), StringComparison.Ordinal));
        await RefusedAsync(pool.GatewayPort, otherIdentity.Certificate);

        await seen;
    }

    [Fact]
    public async Task The_silo_port_refuses_the_backend_certificate_and_a_certificate_of_another_pool()
    {
        await using var pool = await StartAsync();
        var other = await rig.DeployAsync();
        var otherIdentity = await PoolCertificateFetch.FetchAsync(other.Backend, CancellationToken.None);
        using var backend = await BackendCertificateAsync();

        var backendSeen = pool.Logs.WaitForAsync(message => message.Contains("silo port", StringComparison.Ordinal) && message.Contains(PoolCertificateSubjects.Backend, StringComparison.Ordinal));
        var otherSeen = pool.Logs.WaitForAsync(message => message.Contains("silo port", StringComparison.Ordinal) && message.Contains(PoolCertificateSubjects.ForPool(other.Id), StringComparison.Ordinal));
        await RefusedAsync(pool.SiloPort, backend.Certificate);
        await RefusedAsync(pool.SiloPort, otherIdentity.Certificate);

        await backendSeen;
        await otherSeen;
    }

    private static async Task<bool> RefusedAsync(int port, X509Certificate2? certificate)
    {
        using var timeout = new CancellationTokenSource(HangGuard);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "pool",
                    ClientCertificates = certificate is null ? null : [certificate],
                },
                timeout.Token);
            await tls.WriteAsync(new byte[1], timeout.Token);
            return await tls.ReadAsync(new byte[1], timeout.Token) == 0;
        }
        catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException)
        {
            return true;
        }
    }

    private static (int First, int Second) FreePortPair()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }

    private async Task<StartedPoolSilo> StartAsync(PoolClusterRig.Pool? existing = null)
    {
        var deployed = existing ?? await rig.DeployAsync();
        var identity = await PoolCertificateFetch.FetchAsync(deployed.Backend, CancellationToken.None);
        var (siloPort, gatewayPort) = FreePortPair();
        var endpoints = new PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null);
        var plan = new PoolSiloPlan(identity, deployed.Backend, endpoints, new PoolAdvertisementChoice.Advertised(IPAddress.Loopback, siloPort, gatewayPort), PoolBuild.Current, PoolFileDirectory.Resolve(deployed.Id, Path.Combine(Path.GetTempPath(), "reeve-silo-" + Guid.NewGuid().ToString("N"))));
        var logs = new CapturingLogs();
        var silo = await PoolSilo.StartAsync(plan, logs, CancellationToken.None).WaitAsync(HangGuard);
        return new StartedPoolSilo(deployed, identity, silo, logs, siloPort, gatewayPort);
    }

    private async Task<BackendCertificate> BackendCertificateAsync()
    {
        var authority = rig.Host.Services.GetRequiredService<IPoolCertificateAuthority>();
        var issued = await authority.IssueBackendClientAsync(CancellationToken.None);
        return new BackendCertificate(issued.LoadCertificate(), issued.LoadCaCertificate());
    }

    private async Task<BackendClient> BackendClientAsync(StartedPoolSilo pool)
    {
        var certificate = await BackendCertificateAsync();
        var validator = PoolCertificateValidator.ForBackendClient(pool.Deployed.Id, pool.Identity.TokenFingerprint, certificate.Ca);
        var clusterId = PoolClusterIds.ClusterIdOf(pool.Deployed.Id);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.UseOrleansClient(client =>
        {
            client.Configure<ClusterOptions>(options =>
            {
                options.ClusterId = clusterId;
                options.ServiceId = clusterId;
            });
            client.UseStaticClustering(new IPEndPoint(IPAddress.Loopback, pool.GatewayPort));
            client.UseTls(certificate.Certificate, options =>
            {
                options.RemoteCertificateMode = RemoteCertificateMode.RequireCertificate;
                options.RemoteCertificateValidation = (remote, _, _) => validator.IsAccepted(remote);
            });
        });
        var host = builder.Build();
        await host.StartAsync().WaitAsync(HangGuard);
        return new BackendClient(host, certificate, host.Services.GetRequiredService<IClusterClient>());
    }

    private sealed record BackendCertificate(X509Certificate2 Certificate, X509Certificate2 Ca) : IDisposable
    {
        public void Dispose()
        {
            Certificate.Dispose();
            Ca.Dispose();
        }
    }

    private sealed record BackendClient(IHost Host, BackendCertificate Certificate, IClusterClient Client) : IDisposable
    {
        public void Dispose()
        {
            Host.Dispose();
            Certificate.Dispose();
        }
    }

    private sealed record StartedPoolSilo(PoolClusterRig.Pool Deployed, PoolIdentity Identity, PoolSilo Silo, CapturingLogs Logs, int SiloPort, int GatewayPort) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Silo.DisposeAsync();
        }
    }

    private sealed class CapturingLogs : ILoggerFactory
    {
        private readonly object gate = new();
        private readonly List<string> messages = [];
        private readonly List<(Func<string, bool> Match, TaskCompletionSource Signal)> waiting = [];

        public Task WaitForAsync(Func<string, bool> match)
        {
            lock (gate)
            {
                if (messages.Any(match))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((match, signal));
                return signal.Task.WaitAsync(HangGuard);
            }
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private void Record(string message)
        {
            lock (gate)
            {
                messages.Add(message);
                foreach (var wait in waiting.Where(wait => wait.Match(message)).ToList())
                {
                    waiting.Remove(wait);
                    wait.Signal.TrySetResult();
                }
            }
        }

        private sealed class Recorder(CapturingLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Record(formatter(state, exception));
        }
    }
}
