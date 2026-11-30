#pragma warning disable CA1861 // Avoid constant arrays as arguments
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperReevaluationDispatcherTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 5, 21, 10, 0, 0, TimeSpan.Zero));
    private readonly StubPhase _phase = new();

    [Fact]
    public async Task Device_snapshot_enqueues_helpers_depending_on_named_key()
    {
        var registry = new HelperGraphTestState();
        var helperId = Guid.NewGuid();
        var dependencies = (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        };
        registry.SetDependencies(helperId, dependencies);

        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        var snapshot = new DeviceStateSnapshot(
            LogicalDeviceId: deviceId,
            SourceId: "kitchen-source-1",
            StateJson: "{\"temperature\":23.4}",
            CapturedAtUtc: _clock.UtcNow);

        await stateFeed.PublishAsync(snapshot, CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId);
        queue.EnqueuedRequests[0].TriggerSource.Should().Be(HelperTriggerSource.Device);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Device_snapshot_dedups_when_helper_references_multiple_keys()
    {
        var registry = new HelperGraphTestState();
        var helperId = Guid.NewGuid();
        registry.SetDependencies(helperId, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:bedroom:temperature",
            "device:bedroom:humidity",
        });

        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "bedroom");

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().HaveCount(1);
        queue.EnqueuedRequests[0].HelperId.Should().Be(helperId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Device_snapshot_enqueues_all_helpers_under_prefix()
    {
        var registry = new HelperGraphTestState();
        var helper1 = Guid.NewGuid();
        var helper2 = Guid.NewGuid();
        registry.SetDependencies(helper1, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:living_room:lux",
        });
        registry.SetDependencies(helper2, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:living_room:occupied",
        });

        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "living_room");

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Select(r => r.HelperId).Should().BeEquivalentTo(new[] { helper1, helper2 });

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Device_snapshot_with_no_dependents_is_a_noop()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        });

        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "garage");

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("garage")]
    [InlineData("kitchen")]
    public async Task A_snapshot_for_a_cached_device_without_dependents_allocates_nothing(string deviceName)
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen_counter:temperature",
        });
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, deviceName);
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);
        var handler = stateFeed.SingleHandler;
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        const int iterations = 10_000;
        for (var i = 0; i < iterations; i++)
            await handler(snapshot, CancellationToken.None);

        var completedSynchronously = 0;
        var allocated = ThreadAllocations.During(iterations, () =>
        {
            if (handler(snapshot, CancellationToken.None).IsCompletedSuccessfully)
                completedSynchronously++;
        });

        completedSynchronously.Should().Be(iterations);
        allocated.Should().Be(0, "the warm dispatch path is allocation-free");
        queue.EnqueuedRequests.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_device_not_named_in_the_current_generation_is_skipped_until_the_next_snapshot()
    {
        var registry = new HelperGraphTestState();
        var helperId = Guid.NewGuid();
        registry.SetDependencies(helperId, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        });
        var deviceId = Guid.NewGuid();
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        var cold = stateFeed.SingleHandler(snapshot, CancellationToken.None);

        cold.IsCompletedSuccessfully.Should().BeTrue();
        queue.EnqueuedRequests.Should().BeEmpty();

        registry.Name(deviceId, "kitchen");
        await stateFeed.SingleHandler(snapshot, CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_snapshot_with_dependents_dispatches_nothing_when_the_pin_is_refused()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");
        registry.RefusePins = true;
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow), CancellationToken.None);

        registry.Runner.Calls.Should().Be(1);
        queue.EnqueuedRequests.Should().BeEmpty();
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_snapshot_dispatches_from_the_pinned_generation()
    {
        var registry = new HelperGraphTestState();
        var pinnedHelper = Guid.NewGuid();
        var currentHelper = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");
        registry.SetDependencies(pinnedHelper, new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        registry.PinnedGeneration = registry.CurrentGeneration;
        registry.SetDependencies(pinnedHelper, new HashSet<string>(StringComparer.Ordinal) { "device:pantry:temperature" });
        registry.SetDependencies(currentHelper, new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow), CancellationToken.None);

        queue.EnqueuedRequests.Select(r => r.HelperId).Should().Equal(pinnedHelper);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_snapshot_without_dependents_takes_no_pin()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "garage");
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, new TestQueue());
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow), CancellationToken.None);

        registry.Runner.Calls.Should().Be(0);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_renamed_device_dispatches_under_its_new_name_in_the_next_snapshot()
    {
        var registry = new HelperGraphTestState();
        var kitchenHelper = Guid.NewGuid();
        var pantryHelper = Guid.NewGuid();
        registry.SetDependencies(kitchenHelper, new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        registry.SetDependencies(pantryHelper, new HashSet<string>(StringComparer.Ordinal) { "device:pantry:temperature" });
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        await stateFeed.PublishAsync(snapshot, CancellationToken.None);
        registry.Name(deviceId, "pantry");
        await stateFeed.PublishAsync(snapshot, CancellationToken.None);

        queue.EnqueuedRequests.Select(r => r.HelperId).Should().Equal(kitchenHelper, pantryHelper);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Loading)]
    public async Task Does_not_dispatch_a_snapshot_while_the_replica_does_not_serve(ReplicaPhase phase)
    {
        var registry = new HelperGraphTestState();
        var helperId = Guid.NewGuid();
        registry.SetDependencies(helperId, new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });
        var deviceId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);
        await dispatcher.StartAsync(CancellationToken.None);
        _phase.Current = phase;
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        await stateFeed.PublishAsync(snapshot, CancellationToken.None);
        _phase.Current = ReplicaPhase.Serving;
        await stateFeed.PublishAsync(snapshot, CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(request => request.HelperId == helperId);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Device_snapshot_with_unresolvable_id_is_a_noop()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        });

        var unknownDeviceId = Guid.NewGuid();

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(unknownDeviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Helper_snapshot_enqueues_helpers_depending_on_named_key()
    {
        var registry = new HelperGraphTestState();
        var dependentId = Guid.NewGuid();
        registry.SetDependencies(dependentId, new HashSet<string>(StringComparer.Ordinal)
        {
            "helper:vacation_mode",
        });

        var changedHelperId = Guid.NewGuid();
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        var stateJson =
            "{\"SourceType\":\"helper\",\"SourceExternalId\":\"helper:" + changedHelperId.ToString("D") +
            "\",\"PropertyKey\":\"value\",\"PreviousValue\":\"false\",\"NewValue\":\"true\"," +
            "\"HelperName\":\"vacation_mode\",\"AttachedToLogicalDeviceId\":null}";

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(
                LogicalDeviceId: changedHelperId,
                SourceId: HelperEventConstants.BuildSourceId(changedHelperId),
                StateJson: stateJson,
                CapturedAtUtc: _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == dependentId);
        queue.EnqueuedRequests[0].TriggerSource.Should().Be(HelperTriggerSource.Helper);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Helper_snapshot_with_camelCase_payload_is_recognised()
    {
        var registry = new HelperGraphTestState();
        var dependentId = Guid.NewGuid();
        registry.SetDependencies(dependentId, new HashSet<string>(StringComparer.Ordinal)
        {
            "helper:vacation_mode",
        });

        var changedHelperId = Guid.NewGuid();
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        var stateJson =
            "{\"sourceType\":\"helper\",\"sourceExternalId\":\"helper:" + changedHelperId.ToString("D") +
            "\",\"propertyKey\":\"value\",\"previousValue\":\"false\",\"newValue\":\"true\"," +
            "\"helperName\":\"vacation_mode\",\"attachedToLogicalDeviceId\":null}";

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(
                LogicalDeviceId: changedHelperId,
                SourceId: HelperEventConstants.BuildSourceId(changedHelperId),
                StateJson: stateJson,
                CapturedAtUtc: _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == dependentId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Helper_snapshot_for_attached_helper_uses_dotted_key_form()
    {
        var registry = new HelperGraphTestState();
        var dependentId = Guid.NewGuid();
        registry.SetDependencies(dependentId, new HashSet<string>(StringComparer.Ordinal)
        {
            "helper:kitchen:count_on",
        });

        var deviceId = Guid.NewGuid();
        var changedHelperId = Guid.NewGuid();
        registry.Name(deviceId, "kitchen");

        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue);

        await dispatcher.StartAsync(CancellationToken.None);

        var stateJson =
            "{\"SourceType\":\"helper\",\"SourceExternalId\":\"helper:" + changedHelperId.ToString("D") +
            "\",\"PropertyKey\":\"value\",\"PreviousValue\":\"0\",\"NewValue\":\"1\"," +
            "\"HelperName\":\"count_on\",\"AttachedToLogicalDeviceId\":\"" + deviceId.ToString("D") + "\"}";

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(
                LogicalDeviceId: changedHelperId,
                SourceId: HelperEventConstants.BuildSourceId(changedHelperId),
                StateJson: stateJson,
                CapturedAtUtc: _clock.UtcNow),
            CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == dependentId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    private static readonly DateTimeOffset FreshnessNow = new(2026, 5, 21, 10, 0, 0, TimeSpan.Zero);
    private static readonly AutomationFreshnessOptions Ttl120 = new() { StaleTtlSeconds = 120 };

    private (StubStateFeed Feed, TestQueue Queue, HelperReevaluationDispatcher Dispatcher) BuildKitchenDeviceDispatcher(
        Guid deviceId, Guid helperId, ISystemClock clock, AutomationFreshnessOptions freshness)
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(helperId, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        });
        registry.Name(deviceId, "kitchen");
        var queue = new TestQueue();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, queue, clock, freshness);
        return (stateFeed, queue, dispatcher);
    }

    private static DeviceStateSnapshot KitchenDeviceSnapshot(Guid deviceId, DateTimeOffset? sourceTimestampUtc) =>
        new(
            LogicalDeviceId: deviceId,
            SourceId: "kitchen-source-1",
            StateJson: "{\"temperature\":23.4}",
            CapturedAtUtc: FreshnessNow,
            SourceTimestampUtc: sourceTimestampUtc);

    [Fact]
    public async Task Stale_device_snapshot_beyond_ttl_does_not_recompute()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, queue, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddMinutes(-5)), CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty(
            "a device state observed 5 minutes ago must NOT trigger a helper recompute (gated, not persisted-blocked)");

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Fresh_device_snapshot_within_ttl_recomputes()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, queue, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddSeconds(-10)), CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Null_source_timestamp_recomputes_fail_open()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, queue, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, sourceTimestampUtc: null), CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId,
            "a snapshot with no source timestamp has unknown age and must fail open (recompute)");

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Future_dated_source_timestamp_recomputes_clock_skew_fail_open()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, queue, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddMinutes(10)), CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId,
            "a future-dated (skewed) source time yields negative age and must fail open (recompute)");

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Disabled_ttl_never_gates_even_for_ancient_device_state()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, queue, dispatcher) = BuildKitchenDeviceDispatcher(
            deviceId, helperId, clock, new AutomationFreshnessOptions { StaleTtlSeconds = 0 });

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddYears(-1)), CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle(r => r.HelperId == helperId,
            "with the gate disabled (TTL 0) staleness is ignored and the recompute is dispatched");

        await dispatcher.StopAsync(CancellationToken.None);
    }

    private HelperReevaluationDispatcher BuildDispatcher(
        StubStateFeed stateFeed,
        HelperGraphTestState registry,
        TestQueue queue,
        ISystemClock? clock = null,
        AutomationFreshnessOptions? freshness = null) =>
        new HelperReevaluationDispatcher(
            stateFeed,
            registry.Graphs,
            registry.View,
            registry.Generations,
            registry.Runner,
            queue,
            TestHelperMetrics.Create(),
            clock ?? _clock,
            _phase,
            Options.Create(freshness ?? new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            NullLogger<HelperReevaluationDispatcher>.Instance);

    private sealed class StubPhase : IReplicaPhase
    {
        public ReplicaPhase Current { get; set; } = ReplicaPhase.Serving;

        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubStateFeed : IDeviceStateFeed
    {
        private readonly List<Func<DeviceStateSnapshot, CancellationToken, Task>> _handlers = new();

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => _handlers.Add(handler);
        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => _handlers.Remove(handler);

        public Func<DeviceStateSnapshot, CancellationToken, Task> SingleHandler => _handlers.Single();

        public async Task PublishAsync(DeviceStateSnapshot snapshot, CancellationToken ct)
        {
            foreach (var h in _handlers.ToList())
                await h(snapshot, ct).ConfigureAwait(false);
        }
    }

    private sealed class TestQueue : IHelperEvaluationQueue
    {
        public List<HelperEvaluationRequest> EnqueuedRequests { get; } = new();

        public int Count => EnqueuedRequests.Count;

        public void Enqueue(HelperEvaluationRequest request)
        {
            EnqueuedRequests.Add(request);
        }

        public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException("TestQueue does not support dequeue.");
    }
}
