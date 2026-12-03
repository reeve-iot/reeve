using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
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

public sealed class PooledEgressEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string GrantedHost = "granted.test";
    private const string ClosedHost = "closed.test";
    private const string OutsideHost = "elsewhere.test";
    private const string SourceId = "fixture-1";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly RecordingLoggerProvider logs = new();
    private readonly RecordingBlockedEgress blocked = new();
    private readonly CapturedCreates creates = new();
    private readonly List<IAsyncDisposable> started = [];
    private readonly List<ProbeFile> probes = [];
    private ILoggerFactory loggers = null!;
    private LoopbackTarget target = null!;
    private PooledInstances instances = null!;
    private PoolEgressGrants grants = null!;
    private PoolEgressProxy proxy = null!;
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        target = new LoopbackTarget(AnswerOkAsync);
        var allowlist = new TestAllowlist();
        allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        var guardOptions = Options.Create(new SsrfGuardOptions());
        var guard = new SsrfGuard(
            guardOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist))
        {
            ResolveHost = (name, _) => Task.FromResult<IPAddress[]>(name == ClosedHost ? [IPAddress.IPv6Loopback] : [IPAddress.Loopback]),
        };
        grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        proxy = new PoolEgressProxy(grants, guard, guardOptions, TimeProvider.System, loggers.CreateLogger<PoolEgressProxy>());
        instances = new PooledInstances([grants], NullLogger<PooledInstances>.Instance);
        var endpoints = new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance);
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [
                new BaselineHostEndpoints(endpoints),
                new EgressHostEndpoints(endpoints, Substitute.For<ITlsRejectionSink>(), Options.Create(new TlsOptions())),
            ],
            new TestHostApplicationLifetime());
        creates.Replicas = supervisor;
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            creates,
            new PoolCalls(() => creates),
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            new PoolEgressAccess(grants, proxy, guardOptions));
        manager = NewManager(pooledTypes: types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await proxy.StartAsync(CancellationToken.None);
        await supervisor.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var service in started)
            {
                await service.DisposeAsync();
            }

            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            try
            {
                await launcher.KillAllAndWaitAsync();
            }
            finally
            {
                supervisor.Dispose();
                try
                {
                    await Guarded(proxy.DisposeAsync().AsTask(), "the proxy to close its connections");
                    await Guarded(target.DisposeAsync().AsTask(), "the loopback server to stop");
                }
                finally
                {
                    loggers.Dispose();
                    foreach (var probe in probes)
                    {
                        probe.Dispose();
                    }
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
        await StartInstanceAsync();

        await FetchAsync();
        await Guarded(proxy.WhenIdleAsync(), "the proxy to close the relayed connection");

        probe.Lines().Should().Contain("fetch 200");
        logs.Entries.Should().ContainSingle(entry => entry.Message.StartsWith($"Plugin connection {GrantedHost}:{target.Port} closed after "));
        blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_plugin_is_refused_a_host_outside_its_grant()
    {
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
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task A_pooled_plugin_is_refused_a_granted_name_that_points_at_a_closed_address()
    {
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
    public async Task A_pooled_plugin_without_http_outbound_has_no_client()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        await StartInstanceAsync();

        await FetchAsync();

        probe.Lines().Should().Contain("no-http-egress").And.NotContain(line => line.StartsWith("fetch "));
        creates.Created.Count.Should().Be(1);
        (creates.Created[0].Egress is null).Should().BeTrue("the instance is created without egress settings");
        target.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task Egress_works_again_after_the_pool_is_killed_and_relaunched()
    {
        GrantHttpOutbound(GrantedHost, ClosedHost);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("http", $"http://{GrantedHost}:{target.Port}/"));
        var first = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start"));
        await FetchAsync();
        creates.Created.Count.Should().Be(1);
        var firstSettings = creates.Created[0].Egress!;
        grants.Authenticate(Encoding.UTF8.GetBytes(firstSettings.Username), Encoding.UTF8.GetBytes(firstSettings.Password))
            .Should().NotBeNull("the running instance's credentials authenticate");
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = Substitute.For<IPluginInstanceManager>();
        forwarding.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(supervisor);
        var recovery = new PoolLossRecovery(observed, instances, forwarding, NullLogger<PoolLossRecovery>.Instance);
        started.Add(new StoppedRecovery(recovery));
        await recovery.StartAsync(CancellationToken.None);
        await Guarded(observed.FirstServedAsync(HangGuard), "the loss recovery to take the replica");

        using (var child = Process.GetProcessById(first.ProcessId))
        {
            child.Kill();
        }

        RequireOk(await Guarded(restarted.Task, "the instance to be restarted on the relaunched pool"));
        var second = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        await FetchAsync();

        second.ProcessId.Should().NotBe(first.ProcessId);
        probe.Lines().Count(line => line == "fetch 200").Should().Be(2);
        creates.Created.Count.Should().Be(2);
        var secondSettings = creates.Created[^1].Egress!;
        secondSettings.Username.Should().Be(firstSettings.Username);
        (secondSettings.Password == firstSettings.Password).Should().BeFalse("a restart draws a new password");
        grants.Authenticate(Encoding.UTF8.GetBytes(firstSettings.Username), Encoding.UTF8.GetBytes(firstSettings.Password))
            .Should().BeNull("the password of the lost pool is refused");
        grants.Authenticate(Encoding.UTF8.GetBytes(secondSettings.Username), Encoding.UTF8.GetBytes(secondSettings.Password))
            .Should().NotBeNull();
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
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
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
            "pool-fixture", _instanceId, logs.CreateLogger("gate"), new OpenEgressAlerts(), blocked, 1024 * 1024);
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
        await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await Guarded(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start"));
    }

    private Task FetchAsync()
    {
        var plugin = manager.GetInputPlugin(_instanceId) ?? throw new InvalidOperationException("The instance is not running.");
        return Guarded(plugin.SendDeviceCommandAsync(SourceId, "fetch", "{}", CancellationToken.None), "the plugin to finish its fetch");
    }

    private sealed class CapturedCreates : IPoolReplicas
    {
        private readonly Lock gate = new();
        private readonly List<CreateInstanceRequest> created = [];
        private readonly Dictionary<PoolReplicaId, PoolReplica> wrapped = [];

        public IPoolReplicas Replicas { get; set; } = null!;

        public IReadOnlyList<CreateInstanceRequest> Created
        {
            get
            {
                lock (gate)
                {
                    return [.. created];
                }
            }
        }

        public PoolReplica? TryGetLocal(string poolId) => Wrap(Replicas.TryGetLocal(poolId));

        public PoolReplica? Find(PoolReplicaId replicaId) => Wrap(Replicas.Find(replicaId));

        public void Abandon(PoolReplicaId replicaId, string reason) => Replicas.Abandon(replicaId, reason);

        public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
            Wrap(await Replicas.WaitForLocalAsync(poolId, cancellationToken))!;

        private PoolReplica? Wrap(PoolReplica? replica)
        {
            if (replica is null)
            {
                return null;
            }

            lock (gate)
            {
                if (!wrapped.TryGetValue(replica.ReplicaId, out var existing))
                {
                    wrapped[replica.ReplicaId] = existing = replica with { Caller = new Recording(replica.Caller, this) };
                }

                return existing;
            }
        }

        private void Record(CreateInstanceRequest request)
        {
            lock (gate)
            {
                created.Add(request);
            }
        }

        private sealed class Recording(IPoolCaller inner, CapturedCreates owner) : IPoolCaller
        {
            public Task<TResponse> CallAsync<TRequest, TResponse>(
                string target,
                TRequest request,
                JsonTypeInfo<TRequest> requestInfo,
                JsonTypeInfo<TResponse> responseInfo,
                PoolCallOptions options,
                CancellationToken cancellationToken)
            {
                if (request is CreateInstanceRequest create)
                {
                    owner.Record(create);
                }

                return inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
            }
        }
    }

    private sealed class StoppedRecovery(PoolLossRecovery recovery) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await recovery.StopAsync(CancellationToken.None);
            recovery.Dispose();
        }
    }
}
