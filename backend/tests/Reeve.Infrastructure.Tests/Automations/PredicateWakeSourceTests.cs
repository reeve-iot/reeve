using AwesomeAssertions;
using NSubstitute;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class PredicateWakeSourceTests
{
    private static readonly Guid Device = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");
    private static readonly Guid OtherDevice = Guid.Parse("0B1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");
    private const string Key = "thermostat.currentTemperature";

    private static string DeviceKey(Guid device) => WorkflowDependencyKeys.PredicatePrefix + device.ToString("D");

    private static WorkflowParkedWait ParkedOn(Guid device, string key) => new(
        Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.Predicate,
        new HashSet<string>(StringComparer.Ordinal)
        {
            DeviceKey(device),
            WorkflowDependencyKeys.PredicatePrefix + device.ToString("D") + "/" + key
        },
        DateTimeOffset.UtcNow);

    private static Dictionary<string, CanonicalCapabilityStateValue?> Report(string key, CanonicalCapabilityStateValue? value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private static (ReeveWorkflowWakeSource Source, List<WorkflowSuspensionWake> Wakes) Listening(KeyedStore store)
    {
        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);
        var wakes = new List<WorkflowSuspensionWake>();
        source.Subscribe((wake, _) =>
        {
            lock (wakes) wakes.Add(wake);
            return Task.CompletedTask;
        });
        return (source, wakes);
    }

    [Fact]
    public async Task A_report_costs_one_keyed_scan_on_the_device_key_however_many_keys_it_carries()
    {
        var row = ParkedOn(Device, Key);
        var store = new KeyedStore(pageRows: 10, row);
        var (source, wakes) = Listening(store);
        var report = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal)
        {
            [Key] = new(CapabilityKind.Number, Number: 21.5),
            ["thermostat.targetTemperature"] = new(CapabilityKind.Number, Number: 20),
            ["thermostat.mode"] = new(CapabilityKind.Enum, Text: "heat"),
            ["thermostat.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
            ["thermostat.humidity"] = null,
        };

        var published = await source.WakeRunsWaitingOnPropertiesAsync(Device, report, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        published.Should().Be(1);
        wakes.Should().ContainSingle();
        store.Calls.Should().Equal((DeviceKey(Device), WorkflowSuspensionScanCursor.Start));
    }

    [Fact]
    public async Task A_report_does_not_wake_a_run_whose_workflow_owner_lost_view_of_the_device()
    {
        var lostView = ParkedOn(Device, Key);
        var stillViewing = ParkedOn(Device, Key);
        var (source, wakes) = Listening(new KeyedStore(pageRows: 10, lostView, stillViewing));
        var owners = new Reeve.Tests.Shared.HidingOwnerDeviceView();
        owners.LoseView(lostView.ExecutionLogId);

        var published = await source.WakeRunsWaitingOnPropertiesAsync(
            Device, Report(Key, new(CapabilityKind.Number, Number: 22)), owners, CancellationToken.None);

        published.Should().Be(1);
        wakes.Should().ContainSingle().Which.SuspensionId.Should().Be(stillViewing.SuspensionId,
            "the run whose owner still views the device gets the value, the other stays parked");
    }

    [Fact]
    public async Task A_short_keyed_page_that_is_not_the_last_is_read_on_until_the_cursor_returns_to_the_start()
    {
        var rows = new[] { ParkedOn(Device, Key), ParkedOn(Device, Key), ParkedOn(Device, Key) };
        var store = new KeyedStore(pageRows: 1, rows);
        var (source, wakes) = Listening(store);

        var published = await source.WakeRunsWaitingOnPropertiesAsync(
            Device, Report(Key, new(CapabilityKind.Number, Number: 22)), Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        published.Should().Be(3, "each page held one row, fewer than asked, and only the cursor back at Start ends the scan");
        wakes.Select(wake => wake.SuspensionId).Should().Equal(rows.Select(row => (Guid?)row.SuspensionId));
        store.Calls.Should().HaveCount(3);
        store.Calls.Select(call => call.After).Should().Equal(
            new[] { WorkflowSuspensionScanCursor.Start }.Concat(store.Handed.Take(2)),
            "each page reads on from the cursor the previous page handed back");
        store.Handed.Last().Should().Be(WorkflowSuspensionScanCursor.Start);
    }

    public static TheoryData<string, CanonicalCapabilityStateValue, object> ValuesByKind() => new()
    {
        { "light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true), true },
        { "switch.channels[2].isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false), false },
        { Key, new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5), 21.5d },
        { "thermostat.mode", new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "heat"), "heat" },
        { "media.title", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "News"), "News" },
        { "media.source", new CanonicalCapabilityStateValue(CapabilityKind.OpenEnum, Text: "hdmi1"), "hdmi1" },
        {
            "vacuum.rooms",
            new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["kitchen", "hall"] },
            new List<string> { "kitchen", "hall" }
        },
    };

    [Theory]
    [MemberData(nameof(ValuesByKind))]
    public async Task A_held_value_wakes_its_row_with_reason_Poll_and_exactly_the_value_in_its_kinds_CLR_type(
        string key, CanonicalCapabilityStateValue held, object expected)
    {
        var row = ParkedOn(Device, key);
        var (source, wakes) = Listening(new KeyedStore(pageRows: 10, row));

        await source.WakeRunsWaitingOnPropertiesAsync(Device, Report(key, held), Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        var wake = wakes.Should().ContainSingle().Subject;
        wake.SuspensionId.Should().Be(row.SuspensionId);
        wake.ExecutionLogId.Should().Be(row.ExecutionLogId);
        wake.Reason.Should().Be(WorkflowSuspensionWakeReasons.Poll);
        wake.Data.Should().BeNull();
        wake.Variables.Should().NotBeNull();
        wake.Variables!.Keys.Should().Equal("value");
        var value = wake.Variables["value"];
        value.Should().NotBeNull().And.BeOfType(expected.GetType());
        value.Should().BeEquivalentTo(expected);
    }

    public static TheoryData<string, CanonicalCapabilityStateValue?> NoValue() => new()
    {
        { "absent", null },
        { "null", null },
        { "toggle without a value", new CanonicalCapabilityStateValue(CapabilityKind.Toggle) },
        { "NaN", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.NaN) },
        { "positive infinity", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.PositiveInfinity) },
        { "negative infinity", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.NegativeInfinity) },
    };

    [Theory]
    [MemberData(nameof(NoValue))]
    public async Task A_report_without_a_value_for_the_rows_key_wakes_nothing(string why, CanonicalCapabilityStateValue? held)
    {
        var (source, wakes) = Listening(new KeyedStore(pageRows: 10, ParkedOn(Device, Key)));
        var report = why == "absent"
            ? Report("thermostat.mode", new(CapabilityKind.Enum, Text: "heat"))
            : Report(Key, held);

        var published = await source.WakeRunsWaitingOnPropertiesAsync(Device, report, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        published.Should().Be(0, why);
        wakes.Should().BeEmpty(why);
    }

    [Fact]
    public async Task A_report_wakes_only_the_rows_parked_on_its_device_and_on_the_keys_it_holds()
    {
        var onThisKey = ParkedOn(Device, Key);
        var onAnotherKey = ParkedOn(Device, "thermostat.mode");
        var onAnotherDevice = ParkedOn(OtherDevice, Key);
        var store = new KeyedStore(pageRows: 10, onThisKey, onAnotherKey, onAnotherDevice);
        var (source, wakes) = Listening(store);

        await source.WakeRunsWaitingOnPropertiesAsync(
            Device, Report(Key, new(CapabilityKind.Number, Number: 19)), Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        wakes.Select(wake => wake.SuspensionId).Should().Equal(onThisKey.SuspensionId);
        store.Calls.Select(call => call.Key).Should().NotBeEmpty().And.OnlyContain(key => key == DeviceKey(Device));
    }

    [Fact]
    public async Task A_canonical_report_published_on_the_typed_feed_reaches_the_waker_until_the_feed_stops()
    {
        var waker = Substitute.For<IWorkflowRunWaker>();
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var hosted = new WorkflowRunPropertyWakeFeed(feed, waker, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, NullLogger<WorkflowRunPropertyWakeFeed>.Instance);
        var report = Report(Key, new(CapabilityKind.Number, Number: 23));

        await hosted.StartAsync(CancellationToken.None);
        await feed.PublishAsync(Snapshot(Device), report, new(Guid.NewGuid(), 1), CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
        await feed.PublishAsync(Snapshot(Device), report, new(Guid.NewGuid(), 2), CancellationToken.None);

        await waker.Received(1).ReportAsync(
            Device, report, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wake_that_fails_is_logged_and_never_thrown_into_the_feed()
    {
        var waker = Substitute.For<IWorkflowRunWaker>();
        waker.ReportAsync(default, default!, default!, default).ReturnsForAnyArgs(Task.FromException<int>(new InvalidOperationException("the parked runs could not be read")));
        var warnings = new List<string>();
        var hosted = new WorkflowRunPropertyWakeFeed(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            waker, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, new WarningLogger(warnings));

        var handling = () => hosted.OnStateAsync(
            Snapshot(Device), Report(Key, new(CapabilityKind.Number, Number: 23)), new(Guid.NewGuid(), 1), CancellationToken.None);

        await handling.Should().NotThrowAsync();
        warnings.Should().ContainSingle().Which.Should().Contain(Device.ToString());
    }

    private static TypedDeviceSnapshot Snapshot(Guid device) => new(
        device, "source", "Thermostat", true, new Dictionary<string, System.Text.Json.JsonElement>(), DateTimeOffset.UtcNow);

    private sealed class KeyedStore(int pageRows, params WorkflowParkedWait[] rows) : IWorkflowSuspensionResumeStore
    {
        public List<(string Key, WorkflowSuspensionScanCursor After)> Calls { get; } = [];

        public List<WorkflowSuspensionScanCursor> Handed { get; } = [];

        public bool Fails { get; init; }

        public Task<WorkflowParkedWaitScan> ScanParkedWaitsByDependencyKeyAsync(
            string dependencyKey, WorkflowSuspensionScanCursor after, int limit, CancellationToken cancellationToken)
        {
            Calls.Add((dependencyKey, after));
            if (Fails)
                throw new InvalidOperationException("the keyed scan failed");

            var matching = rows.Where(row => row.DependencyKeys.Contains(dependencyKey)).ToList();
            var from = after.AfterSuspensionId is { } last ? matching.FindIndex(row => row.SuspensionId == last) + 1 : 0;
            var page = matching.Skip(from).Take(Math.Min(pageRows, limit)).ToList();
            var next = from + page.Count >= matching.Count
                ? WorkflowSuspensionScanCursor.Start
                : new WorkflowSuspensionScanCursor(0)
                {
                    AfterSuspendedAtUtc = page[^1].SuspendedAtUtc,
                    AfterSuspensionId = page[^1].SuspensionId
                };
            Handed.Add(next);
            return Task.FromResult(new WorkflowParkedWaitScan(page, next));
        }

        public Task<WorkflowParkedWaitScan> ScanParkedWaitsAsync(
            WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("a predicate wake reads through the keyed scan only");

        public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ResumeContext?> TryResolveAsync(
            Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ReleaseAsync(
            Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class WarningLogger(List<string> sink) : ILogger<WorkflowRunPropertyWakeFeed>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) sink.Add(formatter(state, exception));
        }
    }
}
