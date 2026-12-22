using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class GrainPooledInstanceHealthTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Started = new(2020, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly Guid instance = Guid.NewGuid();
    private readonly HealthGrains grains = new();
    private readonly IPoolClients clients = Substitute.For<IPoolClients>();
    private readonly PooledProxies proxies;

    public GrainPooledInstanceHealthTests()
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, TimeProvider.System)
            .Create(Type, "1.0.0", new PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        clients.For(Pool).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var callers = new GrainPoolCallers(clients, bindings, TimeProvider.System, _ => grains);
        proxies = new PooledProxies(registry, () => callers, Substitute.For<Reeve.Cluster.IClusterGenerations>(), TimeProvider.System);
    }

    [Fact]
    public async Task A_read_shows_the_health_the_supervisor_observed_and_fetches_the_instance_s_own_health_for_the_next_read()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Degraded, "no command channel yet", Started));
        grains.Answer = new PluginHealthReport(PluginHealthStatus.Healthy, "ready", Started.AddSeconds(2));

        var first = proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        var second = proxies.HealthOf(instance);

        first.Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Degraded && report.Message == "no command channel yet");
        second.Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Healthy && report.Message == "ready");
        grains.Calls.Should().NotBeEmpty().And.OnlyContain(sent => sent.Route == new PoolCallRoute.Instance(instance) && sent.Call.Target == LifecycleTargets.Health);
    }

    [Fact]
    public async Task An_observation_older_than_the_health_the_proxy_read_does_not_replace_it_and_a_newer_one_does()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Degraded, "starting", Started));
        grains.Answer = new PluginHealthReport(PluginHealthStatus.Healthy, "ready", Started.AddSeconds(5));
        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        proxies.Apply(Pool, Observed(InstanceHealthStatus.Degraded, "starting", Started));
        var afterOlder = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Unhealthy, "lost the bus", Started.AddSeconds(9)));
        var afterNewer = proxies.HealthOf(instance)!;

        afterOlder.Status.Should().Be(PluginHealthStatus.Healthy);
        afterNewer.Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Unhealthy && report.Message == "lost the bus");
    }

    [Fact]
    public async Task A_read_that_started_before_an_observation_was_placed_does_not_replace_it_and_a_failed_read_s_own_clock_does_not_hold_off_a_later_observation()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Degraded, "starting", Started));
        grains.Answer = new PluginHealthReport(PluginHealthStatus.Degraded, "read before the sweep", Started.AddSeconds(1));
        var held = grains.Hold();
        proxies.HealthOf(instance);
        await grains.Entered.WaitAsync(HangGuard);
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, "swept", Started.AddSeconds(2)));
        held.SetResult();
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        var afterLateRead = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        grains.NotRunning = true;
        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        var failed = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, "swept again", Started.AddSeconds(3)));
        var afterFailure = proxies.HealthOf(instance)!;

        afterLateRead.Message.Should().Be("swept");
        failed.Status.Should().Be(PluginHealthStatus.Unhealthy);
        failed.CheckedAtUtc.Should().BeAfter(Started.AddSeconds(3));
        afterFailure.Message.Should().Be("swept again");
    }

    [Fact]
    public async Task A_plugin_that_turns_healthy_after_a_degraded_start_reads_healthy_while_every_sweep_and_ensure_repeats_the_start_s_health_during_its_reads()
    {
        var startHealth = Observed(InstanceHealthStatus.Degraded, "No workload-command channel", Started);
        proxies.Apply(Pool, startHealth);
        var seen = new List<PluginHealthStatus>();

        for (var poll = 1; poll <= 6; poll++)
        {
            grains.Answer = new PluginHealthReport(PluginHealthStatus.Healthy, "Ready", Started.AddSeconds(10 * poll));
            var held = grains.Hold();
            seen.Add(proxies.HealthOf(instance)!.Status);
            await grains.Entered.WaitAsync(HangGuard);
            proxies.Apply(Pool, startHealth);
            if (poll % 3 == 0)
            {
                proxies.Apply(Pool, startHealth);
            }

            held.SetResult();
            await Proxy().HealthSettled.WaitAsync(HangGuard);
        }

        seen.Add(proxies.HealthOf(instance)!.Status);
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        seen.Skip(1).Should().AllBeEquivalentTo(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_failed_read_stands_against_repeats_of_an_observation_already_placed_and_gives_way_to_a_newer_one()
    {
        var startHealth = Observed(InstanceHealthStatus.Healthy, "Ready", Started);
        proxies.Apply(Pool, startHealth);
        grains.NotRunning = true;
        var held = grains.Hold();
        proxies.HealthOf(instance);
        await grains.Entered.WaitAsync(HangGuard);
        proxies.Apply(Pool, startHealth);
        held.SetResult();
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        var failed = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        proxies.Apply(Pool, startHealth);
        var afterRepeat = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, "Ready again", Started.AddSeconds(1)));
        var afterNewer = proxies.HealthOf(instance)!;

        failed.Status.Should().Be(PluginHealthStatus.Unhealthy);
        afterRepeat.Status.Should().Be(PluginHealthStatus.Unhealthy);
        afterNewer.Message.Should().Be("Ready again");
    }

    [Fact]
    public async Task A_read_that_answers_the_report_already_placed_again_replaces_a_failed_read()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, "Ready", Started));
        grains.NotRunning = true;
        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);
        var failed = proxies.HealthOf(instance)!;
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        grains.NotRunning = false;
        grains.Answer = new PluginHealthReport(PluginHealthStatus.Healthy, "Ready", Started);
        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        failed.Status.Should().Be(PluginHealthStatus.Unhealthy);
        proxies.HealthOf(instance)!.Message.Should().Be("Ready");
    }

    [Fact]
    public async Task A_read_the_instance_grain_does_not_answer_with_a_running_instance_shows_unhealthy()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, null, Started));
        grains.NotRunning = true;

        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        proxies.HealthOf(instance)!.Status.Should().Be(PluginHealthStatus.Unhealthy);
    }

    [Fact]
    public async Task A_read_while_the_pool_has_no_client_on_this_replica_shows_the_pool_not_running()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, null, Started));
        clients.For(Pool).Returns(new PoolClientResult.NotConnected("dialing"));

        proxies.HealthOf(instance);
        await Proxy().HealthSettled.WaitAsync(HangGuard);

        proxies.HealthOf(instance)!.Status.Should().Be(PluginHealthStatus.Faulted);
        grains.Calls.Should().BeEmpty();
    }

    [Fact]
    public void A_proxy_of_a_pool_this_replica_cannot_reach_reads_unknown_and_asks_the_instance_nothing()
    {
        proxies.Apply(Pool, Observed(InstanceHealthStatus.Healthy, null, Started));
        proxies.Reach(new HashSet<string>());

        proxies.HealthOf(instance)!.Status.Should().Be(PluginHealthStatus.Unknown);
        Proxy().HealthSettled.IsCompleted.Should().BeTrue();
        grains.Calls.Should().BeEmpty();
    }

    private GrainPooledInstance Proxy() => (GrainPooledInstance)proxies.Find(instance)!.Plugin;

    private PoolObserved Observed(InstanceHealthStatus status, string? message, DateTimeOffset checkedAt) =>
        new(1, "build", [new ObservedInstance(instance, 7, Running(status, message, checkedAt))], ObservationStamps.Fixed);

    private static InstanceState.Running Running(InstanceHealthStatus status, string? message, DateTimeOffset checkedAt) =>
        new(
            [],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(status, message, checkedAt),
            7);

    private sealed class HealthGrains : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        private readonly object gate = new();
        private readonly List<(PoolCallRoute Route, PoolCall Call)> calls = [];

        public PluginHealthReport Answer { get; set; } = new(PluginHealthStatus.Healthy, null, Started);

        public bool NotRunning { get; set; }

        private TaskCompletionSource? held;
        private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered
        {
            get
            {
                lock (gate)
                {
                    return entered.Task;
                }
            }
        }

        public TaskCompletionSource Hold()
        {
            lock (gate)
            {
                held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return held;
            }
        }

        public IReadOnlyList<(PoolCallRoute Route, PoolCall Call)> Calls
        {
            get
            {
                lock (gate)
                {
                    return [.. calls];
                }
            }
        }

        public async Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            TaskCompletionSource? waiting;
            TaskCompletionSource arrived;
            lock (gate)
            {
                calls.Add((route, call));
                waiting = held;
                held = null;
                arrived = entered;
            }

            arrived.TrySetResult();
            if (waiting is not null)
            {
                await waiting.Task;
            }

            return NotRunning
                ? new CallResult.NotRunning()
                : new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(Answer, PoolPluginJson.Default.PluginHealthReport));
        }
    }
}
