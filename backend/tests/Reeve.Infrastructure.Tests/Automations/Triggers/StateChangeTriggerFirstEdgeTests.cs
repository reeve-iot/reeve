using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeTriggerFirstEdgeTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-07T10:00:00Z");
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(120);
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly Guid ActiveSource = Guid.NewGuid();
    private static readonly Guid OtherSource = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task A_fresh_instance_fires_on_the_first_real_edge_from_the_row_the_write_replaced()
    {
        using var home = new Home();
        home.Write(home.Motion(false));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));

        replica.Fires.Should().Be(1, "the radar was false when the trigger was armed, and the first change is the alarm");
    }

    [Fact]
    public async Task After_the_first_edge_later_edges_keep_firing_and_a_re_report_does_not()
    {
        using var home = new Home();
        home.Write(home.Motion(false));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1, "a re-report is not a change");

        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(2);
    }

    [Fact]
    public async Task The_first_report_the_device_ever_makes_only_seeds()
    {
        using var home = new Home();
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(0, "nothing says the radar was false before its first report");

        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1);
    }

    [Fact]
    public async Task A_replaced_row_that_cannot_be_read_by_the_key_only_seeds()
    {
        using var home = new Home();
        home.Write(home.Motion(null));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(0, "the replaced row never reported the key, so it names no previous value");

        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1);
    }

    [Fact]
    public async Task A_path_addressed_channel_key_fires_on_the_first_edge_and_keeps_firing()
    {
        using var home = new Home();
        home.Write(home.Switch(isOn: false));
        await using var replica = await Replica.ArmAsync(home, new Dictionary<string, string>
        {
            ["deviceId"] = DeviceId.ToString(),
            ["canonicalCapabilityKey"] = "switch.channels[0].isOn",
            ["toValue"] = "true",
        });

        await replica.Receive(home.Write(home.Switch(isOn: true)));
        replica.Fires.Should().Be(1, "the replaced row is read by the same path as the current value");

        await replica.Receive(home.Write(home.Switch(isOn: false)));
        await replica.Receive(home.Write(home.Switch(isOn: true)));
        replica.Fires.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_raw_only_snapshot_after_the_edge_does_not_fire_a_second_time(bool fromActiveSource)
    {
        using var home = new Home();
        home.Write(home.Motion(false));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));
        await replica.Receive(home.RawOnly(fromActiveSource));

        replica.Fires.Should().Be(1, "the raw-only report reads as the same canonical value the edge already recorded");
    }

    [Fact]
    public async Task A_raw_only_snapshot_on_a_fresh_instance_only_seeds()
    {
        using var home = new Home();
        home.Write(home.Motion(true));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.RawOnly(fromActiveSource: false));
        replica.Fires.Should().Be(0);

        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1);
    }

    [Fact]
    public async Task A_replaced_row_of_a_source_that_is_not_the_active_one_is_never_a_previous()
    {
        using var home = new Home();
        home.Write(home.Motion(false), OtherSource);
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true), OtherSource));

        replica.Fires.Should().Be(0, "the trigger reads the active source's value, which the other source's row says nothing about");
    }

    [Fact]
    public async Task A_retained_replay_of_the_same_value_is_no_edge_and_the_next_real_change_fires()
    {
        using var home = new Home();
        home.Write(home.Motion(false));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(false)));
        replica.Fires.Should().Be(0);

        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1, "the replay did not blind the next change");
    }

    [Fact]
    public async Task A_stale_report_the_gate_drops_leaves_the_next_fresh_change_its_edge()
    {
        using var home = new Home();
        home.Write(home.Motion(true));
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        home.Clock.UtcNow = T0.AddMinutes(10);
        await replica.Receive(home.Write(home.Motion(false), observedAt: T0.AddMinutes(1)));
        replica.Fires.Should().Be(0);

        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1);
    }

    [Fact]
    public async Task An_instance_that_missed_writes_takes_the_replaced_row_as_its_reference()
    {
        using var home = new Home();
        await using var replica = await Replica.ArmAsync(home, MotionConfig());
        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        replica.Fires.Should().Be(1);

        home.Write(home.Motion(false));

        await replica.Receive(home.Write(home.Motion(true)));

        replica.Fires.Should().Be(2, "the device was false in between, whatever this instance last saw");
    }

    [Fact]
    public async Task A_report_this_instance_saw_but_the_gate_dropped_is_not_a_missed_write()
    {
        using var home = new Home();
        await using var replica = await Replica.ArmAsync(home, MotionConfig());
        await replica.Receive(home.Write(home.Motion(false)));

        home.Clock.UtcNow = T0.AddMinutes(10);
        await replica.Receive(home.Write(home.Motion(true), observedAt: T0.AddMinutes(1)));
        replica.Fires.Should().Be(0, "dropped by the gate");

        await replica.Receive(home.Write(home.Motion(true)));

        replica.Fires.Should().Be(1, "the instance's own reference stays false");
    }

    [Fact]
    public async Task On_one_replica_in_normal_flow_the_instances_own_reference_wins()
    {
        using var home = new Home();
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(home.Write(home.Motion(true)));
        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));
        await replica.Receive(home.Write(home.Motion(true)));
        await replica.Receive(home.Write(home.Motion(false)));
        await replica.Receive(home.Write(home.Motion(true)));

        replica.Fires.Should().Be(2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_from_to_trigger_fires_only_out_of_the_from_value_even_on_the_first_edge(bool replacedValue, int fires)
    {
        using var home = new Home();
        home.Write(home.Motion(replacedValue));
        var config = MotionConfig();
        config["fromValue"] = "false";
        await using var replica = await Replica.ArmAsync(home, config);

        await replica.Receive(home.Write(home.Motion(true)));

        replica.Fires.Should().Be(fires);
    }

    [Fact]
    public async Task A_threshold_trigger_fires_on_the_first_crossing_after_arming()
    {
        using var home = new Home();
        home.Write(home.Temperature(20));
        await using var replica = await Replica.ArmAsync(home, new Dictionary<string, string>
        {
            ["deviceId"] = DeviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = StateChangeComparison.GreaterThanOrEqual,
            ["toValue"] = "30",
        });

        await replica.Receive(home.Write(home.Temperature(35)));
        await replica.Receive(home.Write(home.Temperature(36)));

        replica.Fires.Should().Be(1, "the crossing fires once and not again while the value stays past it");
    }

    [Fact]
    public async Task A_publisher_with_no_write_seeds_on_its_first_sighting()
    {
        using var home = new Home();
        await using var replica = await Replica.ArmAsync(home, MotionConfig());

        await replica.Receive(Unwritten("true"));
        replica.Fires.Should().Be(0);

        await replica.Receive(Unwritten("false"));
        await replica.Receive(Unwritten("true"));
        replica.Fires.Should().Be(1);

        static Report Unwritten(string value) => new(
            new DeviceStateSnapshot(DeviceId, "location", null, T0)
            {
                CanonicalState = new Dictionary<string, string?> { ["sensor.motionDetected"] = value },
            },
            Write: null);
    }

    [Fact]
    public void A_write_by_another_source_carries_nothing_to_compare()
    {
        var write = DeviceStateWriteBuilder.For(false, OtherSource, 5, true, StoredMotion(false), descriptor: null);

        write.Should().BeNull();
    }

    [Fact]
    public void A_raw_only_write_carries_its_version_and_no_replaced_state()
    {
        var write = DeviceStateWriteBuilder.For(true, ActiveSource, 5, false, StoredMotion(false), descriptor: null);

        write.Should().NotBeNull();
        write!.Version.Should().Be(5);
        write.Replaced.Should().BeNull();
    }

    [Fact]
    public void The_replaced_state_reads_a_key_the_row_holds_and_misses_one_it_does_not()
    {
        var write = DeviceStateWriteBuilder.For(true, ActiveSource, 5, true, StoredMotion(false), descriptor: null)!;

        write.Replaced!("sensor.motionDetected").Should().Be((true, "false"));
        write.Replaced("sensor.leakDetected").Found.Should().BeFalse();
        write.Replaced("switch.channels[0].isOn").Found.Should().BeFalse("a channel no descriptor declares cannot be read");
    }

    private static string StoredMotion(bool? motion) => JsonSerializer.Serialize(
        new CanonicalContracts.SensorDevice(Guid.NewGuid(), "ext", "Radar", Online: true, LastUpdateUtc: T0, MotionDetected: motion),
        SinkOptions);

    private static Dictionary<string, string> MotionConfig() => new()
    {
        ["deviceId"] = DeviceId.ToString(),
        ["canonicalCapabilityKey"] = "sensor.motionDetected",
        ["toValue"] = "true",
    };

    private sealed class Home : IDisposable
    {
        private static readonly JsonDocument SwitchDescriptor = JsonDocument.Parse(
            """{"deviceType":0,"capabilities":[{"key":"switch.channels","kind":5,"controllable":true,"label":"Channels","channels":[{"number":0,"label":"Main"}],"channelLabels":[{"index":0,"label":"Main"}]}]}""");

        private readonly Dictionary<Guid, (string? TypedState, long Version)> _rows = new();
        private readonly ReeveDbContext _db;
        private readonly DeviceSource _activeSource;
        private readonly CanonicalContracts.CapabilityAvailabilityDescriptor? _switchDescriptor = DeviceProjection.DeserializeAvailabilityDescriptor(SwitchDescriptor);

        public Home()
        {
            _db = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            _activeSource = new DeviceSource(Guid.NewGuid(), "ext-device", "Sensor", "1.0", T0);
            _db.LogicalDevices.Add(new LogicalDevice(DeviceId, "Sensor", "Device", roomId: null, _activeSource, T0));
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(_activeSource.Id, JsonDocument.Parse("{}"), T0, T0, typedStateJson: null, capabilityDescriptorJson: SwitchDescriptor));
            _db.SaveChanges();

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(_db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            ScopeFactory = Substitute.For<IServiceScopeFactory>();
            ScopeFactory.CreateScope().Returns(scope);
        }

        public IServiceScopeFactory ScopeFactory { get; }

        public TestClock Clock { get; } = new(T0);

        public CanonicalContracts.CanonicalDevice Motion(bool? motion) =>
            new CanonicalContracts.SensorDevice(DeviceId, "ext-device", "Radar", Online: true, Clock.UtcNow, MotionDetected: motion);

        public CanonicalContracts.CanonicalDevice Temperature(double celsius) =>
            new CanonicalContracts.SensorDevice(DeviceId, "ext-device", "Thermometer", Online: true, Clock.UtcNow, Temperature: celsius);

        public CanonicalContracts.CanonicalDevice Switch(bool isOn) =>
            new CanonicalContracts.SwitchDevice(
                DeviceId, "ext-device", "Wall switch", Online: true, Clock.UtcNow,
                Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: isOn, Label: "Main") });

        public Report Write(CanonicalContracts.CanonicalDevice state, Guid? source = null, DateTimeOffset? observedAt = null)
        {
            var reporting = source ?? ActiveSource;
            var fromActive = reporting == ActiveSource;
            var observed = observedAt ?? state.LastUpdateUtc;
            state = state with { LastUpdateUtc = observed };
            var descriptor = state is CanonicalContracts.SwitchDevice ? _switchDescriptor : null;
            var typed = JsonSerializer.Serialize(state, state.GetType(), SinkOptions);

            _rows.TryGetValue(reporting, out var replaced);
            var version = replaced.Version + 1;
            _rows[reporting] = (typed, version);
            if (fromActive)
            {
                var row = _db.DeviceCurrentStates.Single(s => s.DeviceSourceId == _activeSource.Id);
                row.Update(JsonDocument.Parse("{}"), Clock.UtcNow, Clock.UtcNow, JsonDocument.Parse(typed));
                _db.SaveChanges();
            }

            return new Report(
                new DeviceStateSnapshot(DeviceId, "ext-device", null, Clock.UtcNow, SourceTimestampUtc: observed)
                {
                    CanonicalState = CanonicalCapabilityValueReader.BuildAll(CanonicalDeviceStateReader.From(state), descriptor),
                },
                DeviceStateWriteBuilder.For(fromActive, reporting, version, true, replaced.TypedState, descriptor));
        }

        public Report RawOnly(bool fromActiveSource)
        {
            var reporting = fromActiveSource ? ActiveSource : OtherSource;
            _rows.TryGetValue(reporting, out var replaced);
            _rows[reporting] = (null, replaced.Version + 1);

            return new Report(
                new DeviceStateSnapshot(DeviceId, "ext-device", """{"state":"raw"}""", Clock.UtcNow),
                DeviceStateWriteBuilder.For(fromActiveSource, reporting, replaced.Version + 1, false, replaced.TypedState, descriptor: null));
        }

        public void Dispose() => _db.Dispose();
    }

    private sealed class Replica : IAsyncDisposable
    {
        private readonly CapturingFeed _feed;
        private readonly StateChangeTriggerPlugin _plugin;
        private int _fires;

        private Replica(CapturingFeed feed, StateChangeTriggerPlugin plugin)
        {
            _feed = feed;
            _plugin = plugin;
        }

        public int Fires => Volatile.Read(ref _fires);

        public static async Task<Replica> ArmAsync(Home home, IReadOnlyDictionary<string, string> config)
        {
            var feed = new CapturingFeed();
            var plugin = (StateChangeTriggerPlugin)new StateChangeTriggerPluginFactory(feed, home.ScopeFactory, home.Clock, Ttl).Create(config);
            var replica = new Replica(feed, plugin);
            await plugin.StartAsync(
                new TriggerContext(Guid.NewGuid(), (_, _, _) =>
                {
                    Interlocked.Increment(ref replica._fires);
                    return Task.CompletedTask;
                }),
                CancellationToken.None);
            return replica;
        }

        public Task Receive(Report report) => _feed.PublishAsync(report.Snapshot, report.Write);

        public ValueTask DisposeAsync() => _plugin.DisposeAsync();
    }

    private sealed record Report(DeviceStateSnapshot Snapshot, DeviceStateWrite? Write);

    private sealed class CapturingFeed : IDeviceStateFeed, IDeviceStateWriteFeed
    {
        private readonly List<Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task>> _handlers = new();

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) =>
            throw new NotSupportedException("The trigger subscribes through the write feed.");

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) =>
            throw new NotSupportedException("The trigger subscribes through the write feed.");

        public void Subscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) => _handlers.Add(handler);

        public void Unsubscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) => _handlers.Remove(handler);

        public async Task PublishAsync(DeviceStateSnapshot snapshot, DeviceStateWrite? write)
        {
            foreach (var handler in _handlers.ToArray())
            {
                await handler(snapshot, write, CancellationToken.None);
            }
        }
    }
}
