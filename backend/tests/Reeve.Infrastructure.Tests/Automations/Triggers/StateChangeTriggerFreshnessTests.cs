using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeTriggerFreshnessTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-08T12:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(120);

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task Stale_source_timestamp_beyond_ttl_does_not_fire()
    {
        await using var harness = TriggerHarness.Create(clockNow: Now, staleTtl: Ttl);
        var (plugin, fired) = await harness.StartSwitchTriggerAsync();

        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now);
        fired().Should().BeFalse("the first snapshot only seeds the last value");

        harness.SetChannel(isOn: false);
        await harness.FireSwitch(isOn: false, sourceTimestampUtc: Now.AddMinutes(-5));
        harness.SetChannel(isOn: true);
        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddMinutes(-5));
        fired().Should().BeFalse("a state observed 5 minutes ago must NOT fire automations (gated, not persisted-blocked)");
    }

    [Fact]
    public async Task Fresh_source_timestamp_within_ttl_fires()
    {
        await using var harness = TriggerHarness.Create(clockNow: Now, staleTtl: Ttl);
        var (plugin, fired) = await harness.StartSwitchTriggerAsync();

        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now);
        fired().Should().BeFalse();

        harness.SetChannel(isOn: false);
        await harness.FireSwitch(isOn: false, sourceTimestampUtc: Now.AddSeconds(-10));
        harness.SetChannel(isOn: true);
        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddSeconds(-10));
        fired().Should().BeTrue("a state observed 10s ago is fresh and must fire");
    }

    [Fact]
    public async Task Null_source_timestamp_fires_fail_open()
    {
        await using var harness = TriggerHarness.Create(clockNow: Now, staleTtl: Ttl);
        var (plugin, fired) = await harness.StartSwitchTriggerAsync();

        await harness.FireSwitch(isOn: true, sourceTimestampUtc: null);
        fired().Should().BeFalse();

        harness.SetChannel(isOn: false);
        await harness.FireSwitch(isOn: false, sourceTimestampUtc: null);
        harness.SetChannel(isOn: true);
        await harness.FireSwitch(isOn: true, sourceTimestampUtc: null);
        fired().Should().BeTrue("a snapshot with no source timestamp has unknown age and must fail open (fire)");
    }

    [Fact]
    public async Task Future_dated_source_timestamp_fires_clock_skew_fail_open()
    {
        await using var harness = TriggerHarness.Create(clockNow: Now, staleTtl: Ttl);
        var (plugin, fired) = await harness.StartSwitchTriggerAsync();

        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddMinutes(10));
        fired().Should().BeFalse();

        harness.SetChannel(isOn: false);
        await harness.FireSwitch(isOn: false, sourceTimestampUtc: Now.AddMinutes(10));
        harness.SetChannel(isOn: true);
        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddMinutes(10));
        fired().Should().BeTrue("a future-dated (skewed) source time yields negative age and must fail open (fire)");
    }

    [Fact]
    public async Task Disabled_ttl_never_gates_even_for_ancient_state()
    {
        await using var harness = TriggerHarness.Create(clockNow: Now, staleTtl: TimeSpan.Zero);
        var (plugin, fired) = await harness.StartSwitchTriggerAsync();

        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddYears(-1));
        fired().Should().BeFalse();

        harness.SetChannel(isOn: false);
        await harness.FireSwitch(isOn: false, sourceTimestampUtc: Now.AddYears(-1));
        harness.SetChannel(isOn: true);
        await harness.FireSwitch(isOn: true, sourceTimestampUtc: Now.AddYears(-1));
        fired().Should().BeTrue("with the gate disabled (TTL 0) staleness is ignored and the trigger fires");
    }

    private static JsonDocument SerializeLikeSink(CanonicalContracts.CanonicalDevice canonical) =>
        JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);

    private sealed class TriggerHarness : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;
        private readonly CapturingFeed _feed = new();
        private readonly TestClock _clock;
        private readonly TimeSpan _staleTtl;
        private readonly Guid _deviceId = Guid.NewGuid();
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TriggerContext _context;
        private bool _fired;

        private TriggerHarness(ReeveDbContext db, IServiceScopeFactory scopeFactory, TestClock clock, TimeSpan staleTtl)
        {
            _db = db;
            _scopeFactory = scopeFactory;
            _clock = clock;
            _staleTtl = staleTtl;
            _context = new TriggerContext(Guid.NewGuid(), (_, _, ct) =>
            {
                _fired = true;
                return Task.CompletedTask;
            });
        }

        public static TriggerHarness Create(DateTimeOffset clockNow, TimeSpan staleTtl)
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

            return new TriggerHarness(db, scopeFactory, new TestClock(clockNow), staleTtl);
        }

        public async Task<(StateChangeTriggerPlugin Plugin, Func<bool> Fired)> StartSwitchTriggerAsync()
        {
            var sw = BuildSwitch(isOn: true);
            var source = new DeviceSource(PluginInstanceId, $"ext-{_deviceId:N}", "Switch", "1.0", Now);
            var device = new LogicalDevice(_deviceId, "Switch", "Wall switch", roomId: null, source, Now);
            _db.LogicalDevices.Add(device);
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, SerializeLikeSink(sw),
                JsonDocument.Parse(
                    """{"deviceType":0,"capabilities":[{"key":"switch.channels","kind":5,"controllable":true,"label":"Channels","channels":[{"number":0,"label":"Main"}],"channelLabels":[{"index":0,"label":"Main"}]}]}""")));
            _db.SaveChanges();

            var config = new Dictionary<string, string>
            {
                ["deviceId"] = _deviceId.ToString(),
                ["canonicalCapabilityKey"] = "switch.channels[0].isOn",
                ["toValue"] = "true",
            };

            var factory = new StateChangeTriggerPluginFactory(_feed, _scopeFactory, _clock, _staleTtl, logger: null);
            var plugin = (StateChangeTriggerPlugin)factory.Create(config);
            await plugin.StartAsync(_context, CancellationToken.None);
            return (plugin, () => _fired);
        }

        public void SetChannel(bool isOn)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == _deviceId);
            var source = device.Sources.First();
            source.CurrentState!.Update(JsonDocument.Parse("{}"), Now, Now, SerializeLikeSink(BuildSwitch(isOn)));
            _db.SaveChanges();
        }

        public Task FireSwitch(bool isOn, DateTimeOffset? sourceTimestampUtc) =>
            _feed.PublishAsync(new DeviceStateSnapshot(
                _deviceId, $"ext-{_deviceId:N}", StateJson: "{}", CapturedAtUtc: _clock.UtcNow,
                SourceTimestampUtc: sourceTimestampUtc));

        private CanonicalContracts.SwitchDevice BuildSwitch(bool isOn) => new(
            _deviceId, $"ext-{_deviceId:N}", "Wall switch", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: isOn, Label: "Main") });

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();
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
