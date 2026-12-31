#pragma warning disable CA1861 // Avoid constant arrays as arguments
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperReevaluationDispatcherTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 5, 21, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Device_snapshot_requests_helpers_depending_on_named_key()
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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

        await dispatcher.StartAsync(CancellationToken.None);

        var snapshot = new DeviceStateSnapshot(
            LogicalDeviceId: deviceId,
            SourceId: "kitchen-source-1",
            StateJson: "{\"temperature\":23.4}",
            CapturedAtUtc: _clock.UtcNow);

        await stateFeed.PublishAsync(snapshot, CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId);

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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        requests.Requested.Should().HaveCount(1);
        requests.Requested.Should().Equal(helperId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Device_snapshot_requests_all_helpers_under_prefix()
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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        requests.Requested.Should().BeEquivalentTo(new[] { helper1, helper2 });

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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        requests.Requested.Should().BeEmpty();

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
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);
        var handler = stateFeed.SingleHandler;
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        const int iterations = 10_000;
        for (var i = 0; i < iterations; i++)
            await handler(snapshot, CancellationToken.None);

        var completedAsynchronously = 0;
        var allocated = ThreadAllocations.During(iterations, () =>
        {
            if (!handler(snapshot, CancellationToken.None).IsCompletedSuccessfully)
                completedAsynchronously++;
        });

        completedAsynchronously.Should().Be(0);
        allocated.Should().Be(0, "the warm dispatch path is allocation-free");
        requests.Requested.Should().BeEmpty();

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
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        var cold = stateFeed.SingleHandler(snapshot, CancellationToken.None);

        cold.IsCompletedSuccessfully.Should().BeTrue();
        requests.Requested.Should().BeEmpty();

        registry.Name(deviceId, "kitchen");
        await stateFeed.SingleHandler(snapshot, CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_snapshot_dispatches_nothing_before_the_configuration_is_loaded()
    {
        var registry = new HelperGraphTestState();
        var deviceId = Guid.NewGuid();
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow), CancellationToken.None);

        requests.Requested.Should().BeEmpty();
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
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);
        var snapshot = new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow);

        await stateFeed.PublishAsync(snapshot, CancellationToken.None);
        registry.Name(deviceId, "pantry");
        await stateFeed.PublishAsync(snapshot, CancellationToken.None);

        requests.Requested.Should().Equal(kitchenHelper, pantryHelper);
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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(unknownDeviceId, "src", "{}", _clock.UtcNow),
            CancellationToken.None);

        requests.Requested.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Helper_snapshot_requests_helpers_depending_on_named_key()
    {
        var registry = new HelperGraphTestState();
        var dependentId = Guid.NewGuid();
        registry.SetDependencies(dependentId, new HashSet<string>(StringComparer.Ordinal)
        {
            "helper:vacation_mode",
        });

        var changedHelperId = Guid.NewGuid();
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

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

        requests.Requested.Should().ContainSingle(id => id == dependentId);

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
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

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

        requests.Requested.Should().ContainSingle(id => id == dependentId);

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

        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);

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

        requests.Requested.Should().ContainSingle(id => id == dependentId);

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_device_report_requests_the_helpers_reading_the_device_by_id()
    {
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var registry = new HelperGraphTestState();
        registry.SetDependencies(helperId, [$"device:{deviceId:N}:temperature"]);
        registry.Name(deviceId, "kitchen");
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(deviceId, "src", "{}", _clock.UtcNow), CancellationToken.None);

        requests.Requested.Should().Equal(helperId);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_changed_helper_requests_the_helpers_reading_it_by_id()
    {
        var changedHelperId = Guid.NewGuid();
        var dependentId = Guid.NewGuid();
        var registry = new HelperGraphTestState();
        registry.SetDependencies(changedHelperId, []);
        registry.SetDependencies(dependentId, [$"helper:{changedHelperId:N}"]);
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests);
        await dispatcher.StartAsync(CancellationToken.None);

        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(
                LogicalDeviceId: changedHelperId,
                SourceId: HelperEventConstants.BuildSourceId(changedHelperId),
                StateJson: "{\"HelperName\":\"armed\",\"AttachedToLogicalDeviceId\":null}",
                CapturedAtUtc: _clock.UtcNow),
            CancellationToken.None);

        requests.Requested.Should().Equal(dependentId);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    private static readonly DateTimeOffset FreshnessNow = new(2026, 5, 21, 10, 0, 0, TimeSpan.Zero);
    private static readonly AutomationFreshnessOptions Ttl120 = new() { StaleTtlSeconds = 120 };

    private (StubStateFeed Feed, RecordingHelperRequests Requests, HelperReevaluationDispatcher Dispatcher) BuildKitchenDeviceDispatcher(
        Guid deviceId, Guid helperId, ISystemClock clock, AutomationFreshnessOptions freshness)
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(helperId, new HashSet<string>(StringComparer.Ordinal)
        {
            "device:kitchen:temperature",
        });
        registry.Name(deviceId, "kitchen");
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests, clock, freshness);
        return (stateFeed, requests, dispatcher);
    }

    private static DeviceStateSnapshot KitchenDeviceSnapshot(Guid deviceId, DateTimeOffset? sourceTimestampUtc) =>
        new(
            LogicalDeviceId: deviceId,
            SourceId: "kitchen-source-1",
            StateJson: "{\"temperature\":23.4}",
            CapturedAtUtc: FreshnessNow,
            SourceTimestampUtc: sourceTimestampUtc);

    [Fact]
    public async Task A_late_device_report_requests_its_helpers_with_its_time()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, requests, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddMinutes(-5)), CancellationToken.None);

        requests.Late.Should().Equal((helperId, FreshnessNow.AddMinutes(-5)));

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_helper_change_from_a_late_report_passes_the_time_on_to_the_helpers_that_read_it()
    {
        var registry = new HelperGraphTestState();
        var dependentId = Guid.NewGuid();
        registry.SetDependencies(dependentId, new HashSet<string>(StringComparer.Ordinal) { "helper:vacation_mode" });
        var requests = new RecordingHelperRequests();
        var stateFeed = new StubStateFeed();
        var dispatcher = BuildDispatcher(stateFeed, registry, requests, new TestClock(FreshnessNow), Ttl120);
        await dispatcher.StartAsync(CancellationToken.None);

        var changedHelperId = Guid.NewGuid();
        await stateFeed.PublishAsync(
            new DeviceStateSnapshot(
                changedHelperId,
                HelperEventConstants.BuildSourceId(changedHelperId),
                """{"HelperName":"vacation_mode","PreviousValue":"false","NewValue":"true"}""",
                CapturedAtUtc: FreshnessNow,
                SourceTimestampUtc: FreshnessNow.AddMinutes(-5)),
            CancellationToken.None);

        requests.Late.Should().Equal((dependentId, FreshnessNow.AddMinutes(-5)));

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Fresh_device_snapshot_within_ttl_recomputes()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, requests, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddSeconds(-10)), CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId);

        requests.Late.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Null_source_timestamp_recomputes_fail_open()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, requests, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, sourceTimestampUtc: null), CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId,
            "a snapshot with no source timestamp has unknown age and must fail open (recompute)");

        requests.Late.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Future_dated_source_timestamp_recomputes_clock_skew_fail_open()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, requests, dispatcher) = BuildKitchenDeviceDispatcher(deviceId, helperId, clock, Ttl120);

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddMinutes(10)), CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId,
            "a future-dated (skewed) source time yields negative age and must fail open (recompute)");

        requests.Late.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Disabled_ttl_never_gates_even_for_ancient_device_state()
    {
        var clock = new TestClock(FreshnessNow);
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var (feed, requests, dispatcher) = BuildKitchenDeviceDispatcher(
            deviceId, helperId, clock, new AutomationFreshnessOptions { StaleTtlSeconds = 0 });

        await dispatcher.StartAsync(CancellationToken.None);

        await feed.PublishAsync(KitchenDeviceSnapshot(deviceId, FreshnessNow.AddYears(-1)), CancellationToken.None);

        requests.Requested.Should().ContainSingle(id => id == helperId,
            "with the gate disabled (TTL 0) staleness is ignored and the recompute is dispatched");

        requests.Late.Should().BeEmpty();

        await dispatcher.StopAsync(CancellationToken.None);
    }

    private HelperReevaluationDispatcher BuildDispatcher(
        StubStateFeed stateFeed,
        HelperGraphTestState registry,
        RecordingHelperRequests requests,
        ISystemClock? clock = null,
        AutomationFreshnessOptions? freshness = null) =>
        new HelperReevaluationDispatcher(
            stateFeed,
            registry.Graphs,
            requests,
            TestHelperMetrics.Create(),
            clock ?? _clock,
            Options.Create(freshness ?? new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            NullLogger<HelperReevaluationDispatcher>.Instance);

    private sealed class StubStateFeed : IDeviceStateWriteFeed
    {
        private readonly List<Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task>> _handlers = new();

        public void Subscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) => _handlers.Add(handler);
        public void Unsubscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) => _handlers.Remove(handler);

        public Func<DeviceStateSnapshot, CancellationToken, Task> SingleHandler =>
            (snapshot, cancellationToken) => _handlers.Single()(snapshot, null, cancellationToken);

        public async Task PublishAsync(DeviceStateSnapshot snapshot, CancellationToken ct)
        {
            foreach (var h in _handlers.ToList())
                await h(snapshot, null, ct).ConfigureAwait(false);
        }
    }
}
