using AwesomeAssertions;
using Xunit;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class EgressProxyRig : IAsyncDisposable
{
    public const string PluginType = "p.type";

    public const string AdvertisedHost = "egress.pools.test";

    public static readonly TimeSpan ConnectTimeout = new SsrfGuardOptions().ConnectTimeout;

    private static readonly PoolReplicaId Replica = PoolReplicaId.New();

    private readonly ILoggerFactory loggers;
    private int resolveCalls;

    private EgressProxyRig(LoopbackTarget target, bool allowLoopback, TimeSpan connectTimeout, PoolEgressProxyOptions? section, bool safeMode)
    {
        Target = target;
        Time = new ObservedTimeProvider();
        Logs = new RecordingLoggerProvider();
        loggers = LoggerFactory.Create(builder => builder.AddProvider(Logs));
        Resolve = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        var allowlist = new TestAllowlist();
        if (allowLoopback)
        {
            allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        }

        var options = Options.Create(new SsrfGuardOptions { ConnectTimeout = connectTimeout });
        Guard = new SsrfGuard(
            options, loggers.CreateLogger<SsrfGuard>(), HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist))
        {
            ResolveHost = (host, token) =>
            {
                Interlocked.Increment(ref resolveCalls);
                return Resolve(host, token);
            },
        };
        Grants = new PoolEgressGrants(loggers.CreateLogger<PoolEgressGrants>());
        Proxy = new PoolEgressProxy(
            Grants, Guard, options, Options.Create(new PluginPoolsOptions { EgressProxy = section }),
            new SafeModeState(safeMode, safeMode ? "test" : null), Time, loggers.CreateLogger<PoolEgressProxy>());
    }

    public ObservedTimeProvider Time { get; }

    public RecordingLoggerProvider Logs { get; }

    public LoopbackTarget Target { get; }

    public SsrfGuard Guard { get; }

    public PoolEgressGrants Grants { get; }

    public PoolEgressProxy Proxy { get; }

    public OpenEgressAlerts Alerts { get; } = new();

    public RecordingBlockedEgress Blocked { get; } = new();

    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; }

    public int ResolveCalls => Volatile.Read(ref resolveCalls);

    public static async Task<EgressProxyRig> StartAsync(
        Func<Socket, Task>? targetHandler = null,
        bool allowLoopback = true,
        TimeSpan? connectTimeout = null,
        bool network = false,
        bool safeMode = false)
    {
        var target = new LoopbackTarget(targetHandler);
        var section = network
            ? new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = AdvertisedHost }
            : null;
        var rig = new EgressProxyRig(target, allowLoopback, connectTimeout ?? ConnectTimeout, section, safeMode);
        try
        {
            await rig.Proxy.StartAsync(TestContext.Current.CancellationToken);
            return rig;
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    public RigInstance Open(params string[] granted) => OpenOn(PoolEgressListener.Loopback, granted);

    public RigInstance OpenOn(PoolEgressListener listener, params string[] granted)
    {
        var id = Guid.NewGuid();
        var scope = PluginEgressScope.FromGrant(PluginHostScope.FromTokens(granted));
        var gate = new PluginEgressGate(
            new PluginConnectPolicy(scope, LanOnlyThroughOwnerAddresses: false), PluginType, id, id,
            Logs.CreateLogger("gate"), Alerts, Blocked, 1024);
        var services = Substitute.For<IPluginHostServices>();
        services.TryGet<PluginEgressGate>().Returns(gate);
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, Replica, services);
        var credentials = Grants.Open(binding, listener)!;
        return new RigInstance(binding, credentials, id);
    }

    public IPEndPoint NetworkEndPoint =>
        new(IPAddress.Loopback, Proxy.AdvertisedEndPoint!.Value.Port);

    public Task<SocksClient> RawClientAsync() => SocksClient.ConnectAsync(Proxy.EndPoint);

    public Task<SocksClient> RawNetworkClientAsync() => SocksClient.ConnectAsync(NetworkEndPoint);

    public async Task<SocksClient> ConnectAsync(
        RigInstance instance, string host, int port, byte command = 1, byte[]? trailing = null, bool onNetwork = false)
    {
        var client = onNetwork ? await RawNetworkClientAsync() : await RawClientAsync();
        try
        {
            (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
            await client.RequestAsync(host, port, command, trailing);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task AssertIdleAsync()
    {
        await Awaited.For(Proxy.WhenIdleAsync(), "the proxy to close every connection");
        Proxy.OpenConnections.Should().Be(0);
    }

    public async ValueTask DisposeAsync()
    {
        await Proxy.DisposeAsync();
        await Target.DisposeAsync();
        loggers.Dispose();
    }
}

internal sealed record RigInstance(PooledBinding Binding, PoolEgressCredentials Credentials, Guid InstanceId);

internal sealed class RecordingBlockedEgress : IBlockedEgressRecorder
{
    private readonly object gate = new();
    private readonly List<BlockedEgressSignal> signals = [];

    public IReadOnlyList<BlockedEgressSignal> Signals
    {
        get
        {
            lock (gate)
            {
                return [.. signals];
            }
        }
    }

    public void Record(BlockedEgressSignal signal)
    {
        lock (gate)
        {
            signals.Add(signal);
        }
    }
}
