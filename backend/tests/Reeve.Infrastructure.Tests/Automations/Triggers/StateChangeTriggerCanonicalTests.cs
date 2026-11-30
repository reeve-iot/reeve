using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeTriggerCanonicalTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-03T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task Canonical_switch_channel_toggle_fires_on_canonical_value_not_raw()
    {
        var deviceId = Guid.NewGuid();
        var sw = new CanonicalContracts.SwitchDevice(
            deviceId, "ext-switch", "Wall switch", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: true, Label: "Main") });

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Switch", "Wall switch", SerializeLikeSink(sw), JsonDocument.Parse(
            """{"deviceType":0,"capabilities":[{"key":"switch.channels","kind":5,"controllable":true,"label":"Channels","channels":[{"number":0,"label":"Main"}],"channelLabels":[{"index":0,"label":"Main"}]}]}"""));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "switch.channels[0].isOn",
            ["toValue"] = "true",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: "{\"garbage\":123}");
        fired().Should().BeFalse("the first snapshot only seeds the last value");

        harness.UpdateTypedState(deviceId, SerializeLikeSink(sw with
        {
            Channels = new[] { new CanonicalContracts.SwitchChannel(0, IsOn: false, Label: "Main") },
        }));
        await harness.Fire(deviceId, rawStateJson: "{\"garbage\":123}");
        fired().Should().BeFalse("canonical value went true→false, target is true");

        harness.UpdateTypedState(deviceId, SerializeLikeSink(sw));
        await harness.Fire(deviceId, rawStateJson: "{\"garbage\":123}");
        fired().Should().BeTrue("canonical channel transitioned false→true which equals toValue");
    }

    [Fact]
    public async Task Canonical_sensor_number_fires_on_invariant_string_of_canonical_value()
    {
        var deviceId = Guid.NewGuid();
        var sensor = new CanonicalContracts.SensorDevice(
            deviceId, "ext-sensor", "Bedroom", Online: true, LastUpdateUtc: Now, Temperature: 20.0);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Sensor", "Bedroom", SerializeLikeSink(sensor));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["fromValue"] = "20",
            ["toValue"] = "21.5",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeFalse();

        harness.UpdateTypedState(deviceId, SerializeLikeSink(sensor with { Temperature = 21.5 }));
        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeTrue("temperature transitioned 20→21.5 which is the configured from→to edge");
    }

    [Fact]
    public async Task Canonical_config_on_device_without_typed_state_is_a_clean_non_fire()
    {
        var deviceId = Guid.NewGuid();

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Cover", "Blind", typedStateJson: null);

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "cover.state",
            ["toValue"] = "open",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        var act = async () =>
        {
            await harness.Fire(deviceId, rawStateJson: "{\"cover.state\":\"closed\"}");
            await harness.Fire(deviceId, rawStateJson: "{\"cover.state\":\"open\"}");
        };

        await act.Should().NotThrowAsync();
        fired().Should().BeFalse("there is no raw fallback; an uncanonicalised device is a clean non-fire");
    }

    [Fact]
    public async Task Vendor_capability_key_only_config_is_a_clean_non_fire()
    {
        var deviceId = Guid.NewGuid();

        await using var harness = TriggerHarness.Create();
        var sw = new CanonicalContracts.SwitchDevice(
            deviceId, "ext-switch", "Wall switch", true, Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: true) });
        harness.SeedDevice(deviceId, "Switch", "Wall switch", SerializeLikeSink(sw));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["capabilityKey"] = "state",
            ["toValue"] = "ON",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        var act = async () =>
        {
            await harness.Fire(deviceId, rawStateJson: "{\"state\":\"OFF\"}");
            await harness.Fire(deviceId, rawStateJson: "{\"state\":\"ON\"}");
        };

        await act.Should().NotThrowAsync();
        fired().Should().BeFalse("the raw device branch does not exist; a capabilityKey-only config does not fire");
    }

    [Fact]
    public async Task Canonical_edge_detection_requires_the_configured_from_value()
    {
        var deviceId = Guid.NewGuid();
        var lockDevice = new CanonicalContracts.LockDevice(
            deviceId, "ext-lock", "Front door", true, Now,
            LockState: CanonicalContracts.LockStateTokens.Unlocked);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Lock", "Front door", SerializeLikeSink(lockDevice));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "lock.lockState",
            ["fromValue"] = "locked",
            ["toValue"] = "unlocked",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: null);
        harness.UpdateTypedState(deviceId, SerializeLikeSink(lockDevice with { LockState = CanonicalContracts.LockStateTokens.Jammed }));
        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeFalse();

        harness.UpdateTypedState(deviceId, SerializeLikeSink(lockDevice with { LockState = CanonicalContracts.LockStateTokens.Unlocked }));
        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeFalse("the configured from-value is 'locked'; a jammed→unlocked edge must not fire");
    }

    [Theory]
    [InlineData("7", "007")]
    [InlineData("1.1", "1.10")]
    public async Task A_text_capability_fires_when_its_text_changes_to_one_that_reads_as_the_same_number(
        string before, string after)
    {
        var deviceId = Guid.NewGuid();
        var lockDevice = new CanonicalContracts.LockDevice(
            deviceId, "ext-lock", "Front door", true, Now,
            LockState: CanonicalContracts.LockStateTokens.Locked, ChangedBy: before);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Lock", "Front door", SerializeLikeSink(lockDevice));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "lock.changedBy",
            ["toValue"] = after,
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: null);
        harness.UpdateTypedState(deviceId, SerializeLikeSink(lockDevice with { ChangedBy = after }));
        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeTrue("a text capability compares text, so the earlier value did not already match");
    }

    [Fact]
    public async Task Canonical_missing_capability_is_a_clean_non_fire()
    {
        var deviceId = Guid.NewGuid();
        var sensor = new CanonicalContracts.SensorDevice(
            deviceId, "ext-sensor", "Bedroom", true, Now, Temperature: 20.0, Humidity: null);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Sensor", "Bedroom", SerializeLikeSink(sensor));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.humidity",
            ["toValue"] = "55",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        var act = async () =>
        {
            await harness.Fire(deviceId, rawStateJson: "{\"sensor.humidity\":\"55\"}");
            await harness.Fire(deviceId, rawStateJson: "{\"sensor.humidity\":\"55\"}");
        };

        await act.Should().NotThrowAsync();
        fired().Should().BeFalse("an absent canonical capability is a clean miss, not a raw fallback");
    }

    [Fact]
    public async Task ContactOpen_StateChange_Trigger_Fires_On_False_To_True_Transition()
    {
        var deviceId = Guid.NewGuid();
        var sensor = new CanonicalContracts.SensorDevice(
            deviceId, "0xdoor01", "Front door", Online: true, LastUpdateUtc: Now,
            ContactOpen: false);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Sensor", "Front door", SerializeLikeSink(sensor));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.contactOpen",
            ["fromValue"] = "false",
            ["toValue"] = "true",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: "{\"garbage\":1}");
        fired().Should().BeFalse("the first snapshot only seeds the last value");

        harness.UpdateTypedState(deviceId, SerializeLikeSink(sensor with { ContactOpen = true }));
        await harness.Fire(deviceId, rawStateJson: "{\"garbage\":1}");
        fired().Should().BeTrue("sensor.contactOpen transitioned false→true which equals the configured from→to edge");
    }

    [Fact]
    public async Task ContactOpen_StateChange_Trigger_Does_Not_Fire_On_True_To_False_Transition()
    {
        var deviceId = Guid.NewGuid();
        var sensor = new CanonicalContracts.SensorDevice(
            deviceId, "0xdoor02", "Front door", Online: true, LastUpdateUtc: Now,
            ContactOpen: false);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Sensor", "Front door", SerializeLikeSink(sensor));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.contactOpen",
            ["fromValue"] = "false",
            ["toValue"] = "true",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeFalse();

        harness.UpdateTypedState(deviceId, SerializeLikeSink(sensor with { ContactOpen = true }));
        await harness.Fire(deviceId, rawStateJson: null);
        fired().Should().BeTrue("false→true should fire");

        var deviceId2 = Guid.NewGuid();
        var sensor2 = new CanonicalContracts.SensorDevice(
            deviceId2, "0xdoor02b", "Front door 2", Online: true, LastUpdateUtc: Now,
            ContactOpen: true);

        await using var harness2 = TriggerHarness.Create();
        harness2.SeedDevice(deviceId2, "Sensor", "Front door 2", SerializeLikeSink(sensor2));

        var config2 = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId2.ToString(),
            ["canonicalCapabilityKey"] = "sensor.contactOpen",
            ["fromValue"] = "false",
            ["toValue"] = "true",
        };

        var plugin2 = harness2.CreatePlugin(config2, out var fired2);
        await plugin2.StartAsync(harness2.Context, CancellationToken.None);

        await harness2.Fire(deviceId2, rawStateJson: null);
        fired2().Should().BeFalse();

        harness2.UpdateTypedState(deviceId2, SerializeLikeSink(sensor2 with { ContactOpen = false }));
        await harness2.Fire(deviceId2, rawStateJson: null);
        fired2().Should().BeFalse("true→false is a close-transition; the trigger expects false→true (open)");
    }

    [Fact]
    public async Task Canonical_ignores_snapshots_for_other_devices()
    {
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        var sensor = new CanonicalContracts.SensorDevice(
            deviceId, "ext-sensor", "Bedroom", true, Now, Temperature: 21.5);

        await using var harness = TriggerHarness.Create();
        harness.SeedDevice(deviceId, "Sensor", "Bedroom", SerializeLikeSink(sensor));

        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["toValue"] = "21.5",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(otherDeviceId, rawStateJson: null);
        fired().Should().BeFalse("a snapshot for another device must be ignored before any canonical read");
    }

    [Fact]
    public async Task Helper_scoped_trigger_fires_on_helper_value_transition()
    {
        var helperId = Guid.NewGuid();

        await using var harness = TriggerHarness.Create();

        var config = new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = "true",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.FireHelper(helperId, previousValue: "false", newValue: "false");
        fired().Should().BeFalse("the first helper event only seeds the last value");

        await harness.FireHelper(helperId, previousValue: "false", newValue: "true");
        fired().Should().BeTrue("the helper value transitioned to the configured toValue");
    }

    [Theory]
    [InlineData("zażółć", "pochmurno")]
    [InlineData("R&B", "<jazz>")]
    public async Task Helper_scoped_trigger_matches_a_text_value_however_the_helper_escaped_it(string target, string other)
    {
        var helperId = Guid.NewGuid();

        await using var harness = TriggerHarness.Create();
        var config = new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["fromValue"] = $"\"{other}\"",
            ["toValue"] = $"\"{target}\"",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.FireHelper(helperId, previousValue: HelperJsonText.Write(other), newValue: HelperJsonText.Write(target));
        fired().Should().BeTrue("the helper's escaped value is the same text the trigger names");
    }

    [Fact]
    public async Task Helper_scoped_trigger_ignores_device_snapshots()
    {
        var helperId = Guid.NewGuid();

        await using var harness = TriggerHarness.Create();
        var config = new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = "true",
        };

        var plugin = harness.CreatePlugin(config, out var fired);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Fire(helperId, rawStateJson: "{\"value\":\"true\"}");
        fired().Should().BeFalse("a device snapshot must not fire a helper-scoped trigger");
    }

    private static JsonDocument SerializeLikeSink(CanonicalContracts.CanonicalDevice canonical) =>
        JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);

    private sealed class TriggerHarness : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;
        private readonly CapturingFeed _feed = new();

        public IServiceScopeFactory ScopeFactory { get; }
        public TriggerContext Context { get; }
        private bool _fired;

        private TriggerHarness(ReeveDbContext db, IServiceScopeFactory scopeFactory)
        {
            _db = db;
            ScopeFactory = scopeFactory;
            Context = new TriggerContext(Guid.NewGuid(), (_, _, ct) =>
            {
                _fired = true;
                return Task.CompletedTask;
            });
        }

        public static TriggerHarness Create()
        {
            var db = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            var serviceProvider = Substitute.For<IServiceProvider>();
            serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(serviceProvider);

            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            return new TriggerHarness(db, scopeFactory);
        }

        public StateChangeTriggerPlugin CreatePlugin(IReadOnlyDictionary<string, string> config, out Func<bool> fired)
        {
            fired = () => _fired;
            var factory = new StateChangeTriggerPluginFactory(_feed, ScopeFactory);
            return (StateChangeTriggerPlugin)factory.Create(config);
        }

        public void SeedDevice(Guid deviceId, string deviceType, string friendlyName, JsonDocument? typedStateJson,
            JsonDocument? descriptorJson = null)
        {
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", deviceType, "1.0", Now);
            var device = new LogicalDevice(deviceId, deviceType, friendlyName, roomId: null, source, Now);
            _db.LogicalDevices.Add(device);
            _db.SaveChanges();

            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, typedStateJson,
                capabilityDescriptorJson: descriptorJson));
            _db.SaveChanges();
        }

        public void UpdateTypedState(Guid deviceId, JsonDocument typedStateJson)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == deviceId);
            var source = device.Sources.First();
            source.CurrentState!.Update(JsonDocument.Parse("{}"), Now, Now, typedStateJson);
            _db.SaveChanges();
        }

        public Task Fire(Guid logicalDeviceId, string? rawStateJson) =>
            _feed.PublishAsync(new DeviceStateSnapshot(logicalDeviceId, $"ext-{logicalDeviceId:N}", rawStateJson ?? "{}", Now));

        public Task FireHelper(Guid helperId, string previousValue, string newValue)
        {
            var envelope = new HelperEventState(
                SourceType: "helper",
                SourceExternalId: HelperEventConstants.BuildSourceId(helperId),
                PropertyKey: "value",
                PreviousValue: previousValue,
                NewValue: newValue,
                HelperName: "test_helper",
                AttachedToLogicalDeviceId: null);

            return _feed.PublishAsync(new DeviceStateSnapshot(
                helperId,
                HelperEventConstants.BuildSourceId(helperId),
                JsonSerializer.Serialize(envelope),
                Now));
        }

        public async ValueTask DisposeAsync()
        {
            await _db.DisposeAsync();
        }
    }

    private sealed class CapturingFeed : IDeviceStateFeed
    {
        private readonly List<Func<DeviceStateSnapshot, CancellationToken, Task>> _handlers = new();

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => _handlers.Add(handler);

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => _handlers.Remove(handler);

        public async Task PublishAsync(DeviceStateSnapshot snapshot)
        {
            foreach (var handler in _handlers.ToArray())
            {
                await handler(snapshot, CancellationToken.None);
            }
        }
    }
}
