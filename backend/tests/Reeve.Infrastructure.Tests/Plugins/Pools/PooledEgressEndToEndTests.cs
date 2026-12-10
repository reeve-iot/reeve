using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization.Metadata;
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
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledEgressEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private protected const string GrantedHost = "granted.test";
    private protected const string ClosedHost = "closed.test";
    private const string OutsideHost = "elsewhere.test";
    private const string SourceId = "fixture-1";
    private protected static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly RecordingBlockedEgress blocked = new();
    private readonly List<ProbeFile> probes = [];
    private protected LoopbackTarget target = null!;
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        target = new LoopbackTarget(AnswerOkAsync);
        var allowlist = new TestAllowlist();
        allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        var guard = new SsrfGuard(
            Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist))
        {
            ResolveHost = (name, _) => Task.FromResult<IPAddress[]>(name == ClosedHost ? [IPAddress.IPv6Loopback] : [IPAddress.Loopback]),
        };
        container = PoolHostContainer.Build(new PoolHostContainerOptions()
        {
            Transport = transport,
            PluginsDirectory = _root,
            Replace = services =>
            {
                services.RemoveAll<SsrfGuard>();
                services.AddSingleton(guard);
            },
            CaptureCreates = true,
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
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
    public async Task A_pooled_plugin_reaches_a_granted_host_through_the_proxy()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        await StartInstanceAsync(probe);

        await FetchAsync();
        await Guarded(container.Proxy.WhenIdleAsync(), "the proxy to close the relayed connection");

        probe.Lines().Should().Contain("fetch 200");
        container.Logs.Entries.Should().ContainSingle(entry => entry.Message.StartsWith($"Plugin connection {GrantedHost}:{target.Port} closed after "));
        blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_plugin_is_refused_a_host_outside_its_grant()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{OutsideHost}:{target.Port}/"));
        await StartInstanceAsync(probe);

        await FetchAsync();

        probe.Lines().Should().Contain("fetch PluginEgressNotAllowedException");
        var signal = blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
        signal.Host.Should().Be(OutsideHost);
        signal.PluginInstanceId.Should().Be(_instanceId);
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task A_pooled_plugin_is_refused_a_granted_name_that_points_at_a_closed_address()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{ClosedHost}:{target.Port}/"));
        await StartInstanceAsync(probe);

        await FetchAsync();

        probe.Lines().Should().Contain("fetch HttpRequestException");
        var signal = blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.Host.Should().Be(ClosedHost);
        signal.PluginInstanceId.Should().Be(_instanceId);
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task A_pooled_plugin_without_http_outbound_has_no_client()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        await StartInstanceAsync(probe);

        await FetchAsync();

        probe.Lines().Should().Contain("no-http-egress").And.NotContain(line => line.StartsWith("fetch "));
        container.Creates.Created.Count.Should().Be(1);
        (container.Creates.Created[0].Grant.Egress is null).Should().BeTrue("the instance is created without egress settings");
        target.Accepted.Should().Be(0);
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

    private protected static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private protected static async Task<T> Guarded<T>(Task<T> waited, string waitedFor)
    {
        await Guarded((Task)waited, waitedFor);
        return await waited;
    }

    private protected void GrantHttpOutbound(params string[] hosts)
    {
        var gate = new PluginEgressGate(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(hosts)), LanOnlyThroughOwnerAddresses: false),
            "pool-fixture", _instanceId, _instanceId, container.Logs.CreateLogger("gate"), new OpenEgressAlerts(), blocked, 1024 * 1024);
        host.Host.TryGet<PluginEgressGate>().Returns(gate);
        host.Host.Has<IHttpEgress>().Returns(true);
    }

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected async Task<PoolReplica> StartInstanceAsync(ProbeFile probe)
    {
        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        RequireOk(await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start"));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        return replica;
    }

    private protected Task FetchAsync()
    {
        var plugin = manager.GetInputPlugin(_instanceId) ?? throw new InvalidOperationException("The instance is not running.");
        return Guarded(plugin.SendDeviceCommandAsync(SourceId, "fetch", "{}", CancellationToken.None), "the plugin to finish its fetch");
    }
}

public sealed class PooledEgressEndToEndTestsOverPipes() : PooledEgressEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task Egress_works_again_after_the_pool_is_killed_and_relaunched()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        var first = await container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start"));
        await FetchAsync();
        container.Creates.Created.Count.Should().Be(1);
        var firstSettings = container.Creates.Created[0].Grant.Egress!;
        (container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(firstSettings.Username), Encoding.UTF8.GetBytes(firstSettings.Password)) is not null).Should().BeTrue("the running instance's credentials authenticate");
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = Substitute.For<IPluginInstanceManager>();
        forwarding.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        var recovery = container.NewLossRecovery(forwarding, observed);
        await recovery.StartAsync(CancellationToken.None);
        await Guarded(observed.FirstServedAsync(HangGuard), "the loss recovery to take the replica");

        using (var child = Process.GetProcessById(first.ProcessId))
        {
            child.Kill();
        }

        RequireOk(await Guarded(restarted.Task, "the instance to be restarted on the relaunched pool"));
        var second = await container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        await FetchAsync();

        second.ProcessId.Should().NotBe(first.ProcessId);
        probe.Lines().Count(line => line == "fetch 200").Should().Be(2);
        container.Creates.Created.Count.Should().Be(2);
        var secondSettings = container.Creates.Created[^1].Grant.Egress!;
        secondSettings.Username.Should().Be(firstSettings.Username);
        (secondSettings.Password == firstSettings.Password).Should().BeFalse("a restart draws a new password");
        (container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(firstSettings.Username), Encoding.UTF8.GetBytes(firstSettings.Password)) is null).Should().BeTrue("the password of the lost pool is refused");
        (container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(secondSettings.Username), Encoding.UTF8.GetBytes(secondSettings.Password)) is not null).Should().BeTrue("the credentials are accepted");
    }
}

public sealed class PooledEgressEndToEndTestsOverWebSocket() : PooledEgressEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task An_egress_plugin_runs_in_the_connecting_process_and_holds_network_listener_credentials()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));

        var replica = await StartInstanceAsync(probe);
        await FetchAsync();

        probe.Lines().Should().Contain($"started {container.ConnectedProcess!.ProcessId}");
        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        replica.ProcessId.Should().Be(container.ConnectedProcess.ProcessId);
        probe.Lines().Should().Contain("fetch 200");
        container.Creates.Created.Count.Should().Be(1);
        var egress = container.Creates.Created[0].Grant.Egress!;
        (container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(egress.Username), Encoding.UTF8.GetBytes(egress.Password)) is null).Should().BeTrue("the loopback listener refuses a credential made for the network listener");
        (container.Grants.Authenticate(PoolEgressListener.Network, Encoding.UTF8.GetBytes(egress.Username), Encoding.UTF8.GetBytes(egress.Password)) is not null).Should().BeTrue("the network listener accepts it");
    }
}
