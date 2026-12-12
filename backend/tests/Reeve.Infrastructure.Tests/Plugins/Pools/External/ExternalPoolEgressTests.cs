using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class ExternalPoolEgressTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string External = "garage";
    private const string GrantedHost = "granted.test";
    private const string ClosedHost = "closed.test";
    private const string OutsideHost = "elsewhere.test";
    private const string SourceId = "fixture-1";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolAssignments assignments = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly RecordingBlockedEgress blocked = new();
    private readonly List<ProbeFile> probes = [];
    private LoopbackTarget target = null!;
    private PoolHostContainer container = null!;
    private PluginInstanceManager manager = null!;

    public ValueTask InitializeAsync()
    {
        target = new LoopbackTarget(AnswerOkAsync);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (manager is not null)
            {
                await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            }
        }
        finally
        {
            try
            {
                if (container is not null)
                {
                    await container.DisposeAsync();
                }
            }
            finally
            {
                await Guarded(target.DisposeAsync().AsTask(), "the loopback server to stop");
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task A_type_in_a_pool_that_connects_from_outside_reaches_an_allowed_host_through_the_network_listener()
    {
        await StartAsync(withProxySection: true);
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        await StartInstanceAsync();

        await FetchAsync();
        await Guarded(container.Proxy.WhenIdleAsync(), "the proxy to close the relayed connection");

        probe.Lines().Should().Contain("fetch 200");
        target.Accepted.Should().Be(1);
        var advertised = container.Proxy.AdvertisedEndPoint!.Value;
        container.Creates.Created.Count.Should().Be(1);
        var egress = container.Creates.Created[0].Grant.Egress!;
        (egress.ProxyHost == advertised.Host).Should().BeTrue("the pool is told the advertised host");
        (egress.ProxyPort == advertised.Port).Should().BeTrue("the pool is told the network listener's port");
        (egress.ProxyPort != container.Proxy.EndPoint.Port).Should().BeTrue("the network listener is not the loopback listener");
        (container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(egress.Username), Encoding.UTF8.GetBytes(egress.Password)) is null).Should().BeTrue("the loopback listener refuses a credential made for the network listener");
        (container.Grants.Authenticate(PoolEgressListener.Network, Encoding.UTF8.GetBytes(egress.Username), Encoding.UTF8.GetBytes(egress.Password)) is not null).Should().BeTrue("the network listener accepts it");
        blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_is_not_allowed_is_refused_at_the_admission_with_a_blocked_egress_signal_that_names_the_type_and_instance()
    {
        await StartAsync(withProxySection: true);
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{OutsideHost}:{target.Port}/"));
        await StartInstanceAsync();

        await FetchAsync();

        probe.Lines().Should().Contain("fetch PluginEgressNotAllowedException");
        var signal = blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
        signal.Host.Should().Be(OutsideHost);
        signal.PluginInstanceId.Should().Be(_instanceId);
        signal.PluginTypeId.Should().Be(FixtureTypeId);
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task A_granted_name_that_resolves_to_a_refused_address_is_refused_by_the_network_listener()
    {
        await StartAsync(withProxySection: true);
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{ClosedHost}:{target.Port}/"));
        await StartInstanceAsync();

        await FetchAsync();

        probe.Lines().Should().Contain("fetch HttpRequestException");
        var signal = blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.Host.Should().Be(ClosedHost);
        signal.PluginInstanceId.Should().Be(_instanceId);
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task Without_the_section_the_type_does_not_start_there_and_the_fault_names_the_section()
    {
        await StartAsync(withProxySection: false);
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);

        var result = await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the start to be refused");

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain("Plugins:Pools:EgressProxy").And.Contain($"'{External}'").And.Contain(FixtureTypeId);
        manager.GetLoadedPlugin(_instanceId).Should().BeNull();
        container.Creates.Created.Count.Should().Be(0, "the start is refused before the credentials are made");
        container.Grants.Count.Should().Be(0, "no grant is made for a start the proxy section refuses");
        target.Accepted.Should().Be(0);
    }

    private async Task StartAsync(bool withProxySection)
    {
        assignments.Assign(FixtureTypeId, External);
        var allowlist = new TestAllowlist();
        allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        var guard = new SsrfGuard(
            Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist))
        {
            ResolveHost = (name, _) => Task.FromResult<IPAddress[]>(name == ClosedHost ? [IPAddress.IPv6Loopback] : [IPAddress.Loopback]),
        };
        container = PoolHostContainer.Build(new PoolHostContainerOptions
        {
            Transport = withProxySection ? PoolTransport.WebSocket : PoolTransport.Pipes,
            PluginsDirectory = _root,
            CaptureCreates = true,
            EgressProxy = withProxySection
                ? new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "127.0.0.1" }
                : null,
            Replace = services =>
            {
                services.RemoveAll<SsrfGuard>();
                services.AddSingleton(guard);
                services.RemoveAll<IPoolAssignments>();
                services.AddSingleton<IPoolAssignments>(assignments);
            },
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    private static async Task AnswerOkAsync(Socket socket)
    {
        var request = new StringBuilder();
        var buffer = new byte[1024];
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (read == 0)
            {
                return;
            }

            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        await socket.SendAsync(
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), SocketFlags.None);
        socket.Shutdown(SocketShutdown.Send);
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The external pool egress rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private static async Task<T> Guarded<T>(Task<T> waited, string waitedFor)
    {
        await Guarded((Task)waited, waitedFor);
        return await waited;
    }

    private void GrantHttpOutbound(params string[] hosts)
    {
        var gate = new PluginEgressGate(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(hosts)), LanOnlyThroughOwnerAddresses: false),
            FixtureTypeId, _instanceId, _instanceId, container.Logs.CreateLogger("gate"), new OpenEgressAlerts(), blocked, 1024 * 1024);
        host.Host.TryGet<PluginEgressGate>().Returns(gate);
        host.Host.Has<IHttpEgress>().Returns(true);
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private async Task StartInstanceAsync()
    {
        await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);
        RequireOk(await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start"));
    }

    private Task FetchAsync()
    {
        var plugin = manager.GetInputPlugin(_instanceId) ?? throw new InvalidOperationException("The instance is not running.");
        return Guarded(plugin.SendDeviceCommandAsync(SourceId, "fetch", "{}", CancellationToken.None), "the plugin to finish its fetch");
    }
}
