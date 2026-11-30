using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeTriggerOperatorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task Fires_when_the_value_crosses_below_and_stays_quiet_while_it_drifts_lower()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(21);
        var plugin = harness.CreatePlugin(Config(deviceId, StateChangeComparison.LessThan, "20"), out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        fires().Should().Be(0, "the first observation only seeds the previous value");

        await harness.Set(deviceId, 19.9);
        fires().Should().Be(1, "19.9 crossed below 20");

        await harness.Set(deviceId, 19.8);
        await harness.Set(deviceId, 15);
        fires().Should().Be(1, "the predicate was already holding");

        await harness.Set(deviceId, 20.5);
        fires().Should().Be(1, "leaving the predicate is not a fire");

        await harness.Set(deviceId, 19.5);
        fires().Should().Be(2, "it crossed below a second time");
    }

    [Fact]
    public async Task Fires_when_the_value_crosses_above()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(25);
        var plugin = harness.CreatePlugin(Config(deviceId, StateChangeComparison.GreaterThan, "22"), out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        await harness.Set(deviceId, 24);
        fires().Should().Be(0, "the predicate held at the first observation and never transitioned");

        await harness.Set(deviceId, 21);
        fires().Should().Be(0);

        await harness.Set(deviceId, 23);
        fires().Should().Be(1);
    }

    [Fact]
    public async Task Fires_from_the_comparison_payload_the_editor_saves()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(21);
        var payload = $$"""{"deviceId":"{{deviceId}}","fromValue":null,"toValue":"22","operator":"gt","canonicalCapabilityKey":"sensor.temperature"}""";
        StateChangeComparison.DescribeConfigurationRefusal(TriggerConfigJson.Parse(payload)).Should().BeNull();
        var plugin = harness.CreatePlugin(Reeve.Infrastructure.Automations.TriggerSyncRunner.ParseTriggerConfiguration(payload), out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        await harness.Set(deviceId, 23);

        fires().Should().Be(1);
    }

    [Fact]
    public async Task Does_not_fire_when_the_observed_value_is_not_a_number()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(21);
        var plugin = harness.CreatePlugin(Config(deviceId, StateChangeComparison.GreaterThanOrEqual, "warm"), out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        await harness.Set(deviceId, 30);
        await harness.Set(deviceId, 5);
        fires().Should().Be(0);
    }

    [Fact]
    public async Task An_unrecognised_operator_never_fires_rather_than_comparing_for_equality()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(21);
        var config = Config(deviceId, "greater", "20");
        var plugin = harness.CreatePlugin(config, out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        await harness.Set(deviceId, 20);
        await harness.Set(deviceId, 19.9);
        fires().Should().Be(0, "admission refuses this config; a hand-edited row must stay silent, not fall back to eq");
    }

    [Fact]
    public async Task With_no_operator_configured_it_still_compares_for_equality()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedSensor(21);
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["toValue"] = "19.5",
        };
        var plugin = harness.CreatePlugin(config, out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId);
        await harness.Set(deviceId, 19.9);
        fires().Should().Be(0, "equality, not a threshold");

        await harness.Set(deviceId, 19.5);
        fires().Should().Be(1);
    }

    private static Dictionary<string, string> Config(Guid deviceId, string @operator, string toValue) => new()
    {
        ["deviceId"] = deviceId.ToString(),
        ["canonicalCapabilityKey"] = "sensor.temperature",
        [StateChangeComparison.OperatorConfigKey] = @operator,
        ["toValue"] = toValue,
    };

    private sealed class TriggerHarness : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;
        private readonly CapturingFeed _feed = new();
        private int _fires;

        public IServiceScopeFactory ScopeFactory { get; }
        public TriggerContext Context { get; }

        private TriggerHarness(ReeveDbContext db, IServiceScopeFactory scopeFactory)
        {
            _db = db;
            ScopeFactory = scopeFactory;
            Context = new TriggerContext(Guid.NewGuid(), (_, _, ct) =>
            {
                Interlocked.Increment(ref _fires);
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

        public StateChangeTriggerPlugin CreatePlugin(IReadOnlyDictionary<string, string> config, out Func<int> fires)
        {
            fires = () => Volatile.Read(ref _fires);
            var factory = new StateChangeTriggerPluginFactory(_feed, ScopeFactory);
            return (StateChangeTriggerPlugin)factory.Create(config);
        }

        public Guid SeedSensor(double temperature)
        {
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", "Sensor", "1.0", Now);
            _db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "Hall sensor", roomId: null, source, Now));
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, temperature)));
            _db.SaveChanges();
            return deviceId;
        }

        public async Task Set(Guid deviceId, double temperature)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == deviceId);
            var source = device.Sources.First();
            source.CurrentState!.Update(JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, temperature));
            _db.SaveChanges();
            await Observe(deviceId);
        }

        public Task Observe(Guid deviceId) =>
            _feed.PublishAsync(new DeviceStateSnapshot(deviceId, $"ext-{deviceId:N}", "{}", Now));

        private static JsonDocument TypedState(Guid deviceId, double temperature)
        {
            var sensor = new CanonicalContracts.SensorDevice(
                deviceId, $"ext-{deviceId:N}", "Hall sensor", Online: true, LastUpdateUtc: Now,
                Temperature: temperature);
            return JsonSerializer.SerializeToDocument(sensor, sensor.GetType(), SinkOptions);
        }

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
