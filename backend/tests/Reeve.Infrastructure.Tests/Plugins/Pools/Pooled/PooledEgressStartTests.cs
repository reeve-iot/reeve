using System.Text;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledEgressStartTests
{
    private const string OutsidePool = "garage";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static async Task<PooledPluginCallException> FailureOf(Func<Task> start) =>
        (await start.Should().ThrowAsync<PooledPluginCallException>()).Which;

    [Fact]
    public async Task An_instance_with_http_outbound_is_created_with_proxy_settings_that_authenticate()
    {
        await using var rig = await Rig.StartAsync();
        var instance = rig.NewInstance(withGate: true);

        await instance.Plugin.StartAsync(CancellationToken.None);

        rig.Caller.Created.Count.Should().Be(1);
        var settings = rig.Caller.Created[0].Grant.Egress!;
        settings.ProxyHost.Should().Be("127.0.0.1");
        settings.ProxyPort.Should().Be(rig.Parts.Proxy.EndPoint.Port);
        settings.Username.Should().Be(instance.Id.ToString("N"));
        settings.ConnectTimeoutMs.Should().Be(7000);
        settings.MaxResponseContentBufferBytes.Should().Be(Rig.GateBufferBytes);
        (rig.Authenticate(settings)?.SubjectId == instance.Id).Should().BeTrue("the credentials are accepted and belong to the instance");
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_with_http_outbound_in_a_pool_that_connects_from_outside_is_refused_while_no_proxy_address_is_configured()
    {
        await using var rig = await Rig.StartAsync(poolId: OutsidePool);
        var instance = rig.NewInstance(withGate: true);

        var first = await FailureOf(() => instance.Plugin.StartAsync(CancellationToken.None));
        var second = await FailureOf(() => instance.Plugin.StartAsync(CancellationToken.None));

        foreach (var failure in new[] { first, second })
        {
            failure.Code.Should().Be(PooledCallFailures.EgressProxyNotConfigured);
            failure.Message.Should().Be(
                "The plugin type 'p.type' uses network egress and runs in the pool 'garage', which connects from outside, "
                + "but no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy).");
        }

        rig.Parts.Grants.Count.Should().Be(0);
        rig.Caller.Created.Count.Should().Be(0);
        rig.Bindings.FindInstance(instance.Id, rig.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task An_instance_with_http_outbound_in_the_default_pool_that_connects_is_refused_while_no_proxy_address_is_configured()
    {
        await using var rig = await Rig.StartAsync(launches: TestPoolLaunches.None());
        var instance = rig.NewInstance(withGate: true);

        var failure = await FailureOf(() => instance.Plugin.StartAsync(CancellationToken.None));

        failure.Code.Should().Be(PooledCallFailures.EgressProxyNotConfigured);
        failure.Message.Should().Be(
            "The plugin type 'p.type' uses network egress and runs in the pool 'default', which connects from outside, "
            + "but no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy).");
        rig.Parts.Grants.Count.Should().Be(0);
        rig.Caller.Created.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_instance_with_http_outbound_in_the_default_pool_that_connects_dials_the_network_listener()
    {
        var section = new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "egress.pools.test" };
        await using var rig = await Rig.StartAsync(launches: TestPoolLaunches.None(), section: section);
        var instance = rig.NewInstance(withGate: true);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var settings = rig.Caller.Created.Single().Grant.Egress!;
        settings.ProxyHost.Should().Be("egress.pools.test");
        settings.ProxyPort.Should().Be(rig.Parts.Proxy.AdvertisedEndPoint!.Value.Port);
        var username = Encoding.UTF8.GetBytes(settings.Username);
        var password = Encoding.UTF8.GetBytes(settings.Password);
        (rig.Parts.Grants.Authenticate(PoolEgressListener.Loopback, username, password) is null).Should().BeTrue("the loopback listener refuses a credential made for the network listener");
        (rig.Parts.Grants.Authenticate(PoolEgressListener.Network, username, password) is not null).Should().BeTrue("the network listener accepts it");
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_without_http_outbound_in_a_pool_that_connects_from_outside_starts_without_proxy_settings()
    {
        await using var rig = await Rig.StartAsync(poolId: OutsidePool);
        var instance = rig.NewInstance(withGate: false);

        await instance.Plugin.StartAsync(CancellationToken.None);

        rig.Caller.Created.Count.Should().Be(1);
        (rig.Caller.Created[0].Grant.Egress is null).Should().BeTrue("the instance has no egress gate, so no proxy is needed");
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_without_http_outbound_is_created_without_egress_settings()
    {
        await using var rig = await Rig.StartAsync();
        var instance = rig.NewInstance(withGate: false);

        await instance.Plugin.StartAsync(CancellationToken.None);

        rig.Caller.Created.Count.Should().Be(1);
        (rig.Caller.Created[0].Grant.Egress is null).Should().BeTrue("the instance is created without egress settings");
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task The_create_request_names_http_egress_and_tls_trust_among_the_facades()
    {
        await using var rig = await Rig.StartAsync();
        var instance = rig.NewInstance(withGate: true, namesFacades: true);

        await instance.Plugin.StartAsync(CancellationToken.None);

        rig.Caller.Created.Count.Should().Be(1);
        rig.Caller.Created[0].Grant.Facades.Should().Contain([HostFacades.HttpEgress, HostFacades.TlsTrust]);
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_the_instance_refuses_its_credentials()
    {
        await using var rig = await Rig.StartAsync();
        var instance = rig.NewInstance(withGate: true);
        await instance.Plugin.StartAsync(CancellationToken.None);
        var settings = rig.Caller.Created.Single().Grant.Egress!;
        (rig.Authenticate(settings) is not null).Should().BeTrue("the credentials are accepted");

        await instance.Plugin.DisposeAsync();

        (rig.Authenticate(settings) is null).Should().BeTrue("the credentials are refused");
    }

    [Theory]
    [InlineData(LifecycleTargets.Create)]
    [InlineData(LifecycleTargets.Start)]
    public async Task A_start_that_fails_refuses_its_credentials(string failingTarget)
    {
        await using var rig = await Rig.StartAsync();
        rig.Caller.FailOn(failingTarget);
        var instance = rig.NewInstance(withGate: true);

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<PooledPluginCallException>();
        (rig.Authenticate(rig.Caller.Created.Single().Grant.Egress!) is null).Should().BeTrue("the credentials are refused");
    }

    [Fact]
    public async Task A_start_that_is_cancelled_refuses_its_credentials()
    {
        await using var rig = await Rig.StartAsync();
        rig.Caller.HoldOn(LifecycleTargets.Create);
        var instance = rig.NewInstance(withGate: true);
        using var cancellation = new CancellationTokenSource();

        var start = instance.Plugin.StartAsync(cancellation.Token);
        await rig.Caller.HeldAsync(LifecycleTargets.Create).WaitAsync(HangGuard);
        var settings = rig.Caller.Created.Single().Grant.Egress!;
        (rig.Authenticate(settings) is not null).Should().BeTrue("the credentials are accepted");
        await cancellation.CancelAsync();

        await start.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        (rig.Authenticate(settings) is null).Should().BeTrue("the credentials are refused");
    }

    [Fact]
    public async Task Losing_the_pool_refuses_its_credentials()
    {
        await using var rig = await Rig.StartAsync();
        var instance = rig.NewInstance(withGate: true);
        await instance.Plugin.StartAsync(CancellationToken.None);
        var settings = rig.Caller.Created.Single().Grant.Egress!;
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CallResult>(new CallResult.Failed("restart is not part of this test", null)));
        var observed = new ObservedReplicas(rig.Publications);
        using var recovery = new PoolLossRecovery(observed, rig.Bindings, manager, Substitute.For<IExternalPoolSessions>(), Substitute.For<IPoolLossOutage>(), NullLogger<PoolLossRecovery>.Instance);
        await recovery.StartAsync(CancellationToken.None);
        try
        {
            await observed.FirstServedAsync(HangGuard);
            await rig.LoseAsync();
            await rig.Cleanup.WhenCalledAsync(1, HangGuard);

            (rig.Authenticate(settings) is null).Should().BeTrue("the credentials are refused");
        }
        finally
        {
            await recovery.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_restart_after_a_dispose_gives_the_instance_a_new_password()
    {
        await using var rig = await Rig.StartAsync();
        var first = rig.NewInstance(withGate: true);
        await first.Plugin.StartAsync(CancellationToken.None);
        var firstSettings = rig.Caller.Created.Single().Grant.Egress!;
        await first.Plugin.DisposeAsync();

        var second = rig.NewInstance(withGate: true, first.Id);
        await second.Plugin.StartAsync(CancellationToken.None);

        var secondSettings = rig.Caller.Created[^1].Grant.Egress!;
        secondSettings.Username.Should().Be(firstSettings.Username);
        (secondSettings.Password == firstSettings.Password).Should().BeFalse("a restart draws a new password");
        (rig.Authenticate(firstSettings) is null).Should().BeTrue("the credentials are refused");
        (rig.Authenticate(secondSettings) is not null).Should().BeTrue("the credentials are accepted");
        await second.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_start_that_replaces_a_running_copy_refuses_the_old_password_and_accepts_the_new_one()
    {
        await using var rig = await Rig.StartAsync();
        var first = rig.NewInstance(withGate: true);
        await first.Plugin.StartAsync(CancellationToken.None);
        var firstSettings = rig.Caller.Created.Single().Grant.Egress!;

        var second = rig.NewInstance(withGate: true, first.Id);
        await second.Plugin.StartAsync(CancellationToken.None);

        var secondSettings = rig.Caller.Created[^1].Grant.Egress!;
        (secondSettings.Password == firstSettings.Password).Should().BeFalse("a restart draws a new password");
        (rig.Authenticate(firstSettings) is null).Should().BeTrue("the credentials are refused");
        (rig.Authenticate(secondSettings) is not null).Should().BeTrue("the credentials are accepted");
        await second.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_proxy_that_is_not_running_fails_the_open_and_leaves_no_grant_behind()
    {
        await using var parts = PooledEgressParts.NotStarted();
        var instanceId = Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(NewGate(instanceId));
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", instanceId, PoolReplicaId.New(), host);

        var open = () => parts.Access.Open(binding, PoolIds.Default);

        open.Should().Throw<InvalidOperationException>();
        parts.Grants.Invoking(grants => grants.Open(binding, PoolEgressListener.Loopback)).Should().NotThrow();
    }

    [Fact]
    public async Task A_proxy_whose_address_is_read_before_it_started_fails_the_open_for_an_outside_pool_before_any_grant()
    {
        await using var parts = PooledEgressParts.NotStarted();
        var instanceId = Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(NewGate(instanceId));
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", instanceId, PoolReplicaId.New(), host);

        var open = () => parts.Access.Open(binding, OutsidePool);

        open.Should().Throw<InvalidOperationException>();
        parts.Grants.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(100, int.MaxValue)]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    public async Task The_connect_timeout_is_clamped_to_a_positive_int(int days, int expectedMs)
    {
        await using var parts = await PooledEgressParts.StartAsync();
        var timeout = days < 0 ? TimeSpan.FromMilliseconds(-5) : TimeSpan.FromDays(days);
        var access = new PoolEgressAccess(parts.Grants, parts.Proxy, Options.Create(new SsrfGuardOptions { ConnectTimeout = timeout }), Substitute.For<IPluginGrantStore>(), PooledEgressParts.EmptyScopes(), TestPoolLaunches.Child());
        var instanceId = Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(NewGate(instanceId));

        var settings = access.Open(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", instanceId, PoolReplicaId.New(), host), PoolIds.Default);

        settings!.ConnectTimeoutMs.Should().Be(expectedMs);
    }

    [Fact]
    public async Task A_start_whose_bind_throws_closes_the_egress_grant()
    {
        await using var rig = await Rig.StartAsync(bindFailsWhenReplacing: true);
        var first = rig.NewInstance(withGate: true);
        await first.Plugin.StartAsync(CancellationToken.None);
        var second = rig.NewInstance(withGate: true, first.Id);

        var start = () => second.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage(ThrowingLogger.Message);
        rig.Bindings.FindInstance(first.Id, rig.ReplicaId).Should().BeNull();
        var failedBinding = rig.Cleanup.Calls[^1];
        rig.Parts.Grants.Invoking(grants => grants.Open(failedBinding, PoolEgressListener.Loopback)).Should().NotThrow();
    }

    [Fact]
    public async Task A_replica_lost_while_the_credentials_are_made_leaves_none_that_authenticate()
    {
        await using var rig = await Rig.StartAsync();
        rig.Caller.FailOn(LifecycleTargets.Create);
        var instance = rig.NewInstance(withGate: true, loseReplicaAtGateLookup: true);

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<PooledPluginCallException>();
        (rig.Authenticate(rig.Caller.Created.Single().Grant.Egress!) is null).Should().BeTrue("the credentials are refused");
    }

    private static PluginEgressGate NewGate(Guid instanceId) =>
        new(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
            "p.type", instanceId, instanceId, NullLogger.Instance, new OpenEgressAlerts(), null, Rig.GateBufferBytes);

    private sealed class ThrowingLogger : ILogger<PooledBindings>
    {
        public const string Message = "the logger failed";

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException(Message);
    }

    private sealed record StartedInstance(Guid Id, PooledPlugin Plugin);

    private sealed class Rig : IAsyncDisposable
    {
        public const long GateBufferBytes = 4096;

        private readonly CancellationTokenSource lost = new();
        private readonly Replica replica;

        private Rig(PooledEgressParts parts, bool bindFailsWhenReplacing, string poolId, PoolLaunches launches)
        {
            Parts = parts;
            Cleanup = new RecordingCleanup(throws: bindFailsWhenReplacing);
            Bindings = bindFailsWhenReplacing
                ? new PooledBindings([parts.Grants, Cleanup], new ThrowingLogger())
                : new PooledBindings([parts.Grants, Cleanup], NullLogger<PooledBindings>.Instance);
            Caller = new ScriptedCaller();
            ReplicaId = PoolReplicaId.New();
            var poolReplica = new PoolReplica(poolId, ReplicaId, Environment.ProcessId, Caller, lost.Token);
            replica = new Replica(poolReplica);
            Replicas = replica;
            var assignments = new FixedPoolAssignments();
            assignments.Assign("p.type", poolId);
            Factory = PooledFactories.Of(Descriptor(), PoolFixtureAssemblies.PathOf("PluginForPool"), Replicas, new PoolCalls(() => Replicas, launches), Bindings, TimeProvider.System, parts.Access, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance), 10_000, assignments: assignments);
        }

        public PooledEgressParts Parts { get; }

        public PoolReplicaId ReplicaId { get; }

        public RecordingCleanup Cleanup { get; }

        public PooledBindings Bindings { get; }

        public ScriptedCaller Caller { get; }

        public IPoolReplicas Replicas { get; }

        public IPoolPublications Publications => replica;

        public PooledPluginFactory Factory { get; }

        public static async Task<Rig> StartAsync(
            bool bindFailsWhenReplacing = false, string poolId = PoolIds.Default, PoolLaunches? launches = null, PoolEgressProxyOptions? section = null)
        {
            var chosen = launches ?? TestPoolLaunches.Child();
            return new(await PooledEgressParts.StartAsync(section, launches: chosen), bindFailsWhenReplacing, poolId, chosen);
        }

        public StartedInstance NewInstance(bool withGate, Guid? instanceId = null, bool namesFacades = false, bool loseReplicaAtGateLookup = false)
        {
            var id = instanceId ?? Guid.NewGuid();
            var fakes = PoolHostFakes.Create();
            if (withGate)
            {
                var gate = NewGate(id);
                var lookups = 0;
                fakes.Host.TryGet<PluginEgressGate>().Returns(_ =>
                {
                    if (loseReplicaAtGateLookup && Interlocked.Increment(ref lookups) == 1)
                    {
                        Bindings.UnbindReplica(ReplicaId);
                    }

                    return gate;
                });
            }

            if (namesFacades)
            {
                fakes.Host.Has<IHttpEgress>().Returns(true);
                fakes.Host.Has<IHostTlsTrust>().Returns(true);
            }

            return new StartedInstance(id, (PooledPlugin)Factory.Create(id, new Dictionary<string, string>(), fakes.Host));
        }

        public PoolEgressGrant? Authenticate(PoolEgressSettings settings) =>
            Parts.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(settings.Username), Encoding.UTF8.GetBytes(settings.Password));

        public async Task LoseAsync()
        {
            replica.Withdraw();
            await lost.CancelAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Caller.ReleaseAll();
            await Parts.DisposeAsync();
            lost.Dispose();
        }

        private static PluginTypeDescriptor Descriptor() =>
            new("p.type", new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false), new PluginPartsDescriptor([], [], []));
    }

    private sealed class Replica(PoolReplica current) : IPoolReplicas, IPoolPublications
    {
        private volatile bool withdrawn;

        public IReadOnlyList<PoolReplica> Published => withdrawn ? [] : [current];

        public IDisposable Observe(Action<PoolReplica> published)
        {
            if (!withdrawn)
            {
                published(current);
            }

            return new NoObservation();
        }

        public void Withdraw() => withdrawn = true;

        public PoolReplica? TryGetLocal(string poolId) => withdrawn ? null : current;

        public PoolReplica? Find(PoolReplicaId replicaId) =>
            !withdrawn && current.ReplicaId == replicaId && !current.Lost.IsCancellationRequested ? current : null;

        public void Abandon(PoolReplicaId replicaId, string reason)
        {
        }

        public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
        {
            if (withdrawn)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return current;
        }
    }

    private sealed class ScriptedCaller : IPoolCaller
    {
        private readonly object gate = new();
        private readonly List<CreateInstanceRequest> created = [];
        private readonly HashSet<string> failing = [];
        private readonly Dictionary<string, TaskCompletionSource> holds = [];
        private readonly Dictionary<string, TaskCompletionSource> reached = [];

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

        public void FailOn(string target)
        {
            lock (gate)
            {
                failing.Add(target);
            }
        }

        public void HoldOn(string target)
        {
            lock (gate)
            {
                holds[target] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task HeldAsync(string target)
        {
            lock (gate)
            {
                return Reached(target).Task;
            }
        }

        public void ReleaseAll()
        {
            lock (gate)
            {
                foreach (var hold in holds.Values)
                {
                    hold.TrySetResult();
                }
            }
        }

        public async Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            Task? held = null;
            bool fails;
            lock (gate)
            {
                if (request is CreateInstanceRequest create)
                {
                    created.Add(create);
                }

                fails = failing.Contains(target);
                if (holds.TryGetValue(target, out var hold))
                {
                    held = hold.Task;
                }

                Reached(target).TrySetResult();
            }

            if (held is not null)
            {
                await held.WaitAsync(cancellationToken);
            }

            if (fails)
            {
                throw new PoolCallException(PluginCallCodes.PluginFailed, "scripted failure");
            }

            object answer = target switch
            {
                LifecycleTargets.Create => new CreateInstanceResponse(new InstanceCapabilities([], new InstanceFacts(null, null, null, null, null, null))),
                LifecycleTargets.Start => new StartInstanceResponse(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), new InstanceMenu(null, null, null, [])),
                LifecycleTargets.Health => new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
                _ => new PoolEmpty(),
            };
            return (TResponse)answer;
        }

        private TaskCompletionSource Reached(string target)
        {
            if (!reached.TryGetValue(target, out var signal))
            {
                reached[target] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return signal;
        }
    }
}
