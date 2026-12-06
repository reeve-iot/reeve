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

public sealed class StateChangeTriggerBatchOrderingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-11T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();
    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task Sees_a_value_that_changed_twice_within_one_ingest_batch()
    {
        await using var harness = TriggerHarness.Create();
        var deviceId = harness.SeedLight(isOn: false);

        var plugin = harness.CreatePlugin(new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "light.isOn",
            ["toValue"] = "true",
        }, out var fires);
        await plugin.StartAsync(harness.Context, CancellationToken.None);

        await harness.Observe(deviceId, isOn: false);
        fires().Should().Be(0, "the first observation only seeds the previous value");

        harness.Write(deviceId, isOn: true);
        harness.Write(deviceId, isOn: false);
        await harness.Observe(deviceId, isOn: true);
        await harness.Observe(deviceId, isOn: false);

        fires().Should().Be(1,
            "the light turned on, and a trigger that reads the value back out of the database after the batch "
            + "committed sees only the final one — the intermediate state is lost, and the automation never fires");
    }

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
            Context = new TriggerContext(Guid.NewGuid(), (_, _, _) =>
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

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var factory = Substitute.For<IServiceScopeFactory>();
            factory.CreateScope().Returns(scope);

            return new TriggerHarness(db, factory);
        }

        public StateChangeTriggerPlugin CreatePlugin(IReadOnlyDictionary<string, string> config, out Func<int> fires)
        {
            fires = () => Volatile.Read(ref _fires);
            return (StateChangeTriggerPlugin)new StateChangeTriggerPluginFactory(_feed, ScopeFactory).Create(config);
        }

        public Guid SeedLight(bool isOn)
        {
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", "Light", "1.0", Now);
            _db.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Hall light", roomId: null, source, Now));
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, isOn)));
            _db.SaveChanges();
            return deviceId;
        }

        public void Write(Guid deviceId, bool isOn)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == deviceId);
            device.Sources.First().CurrentState!.Update(JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, isOn));
            _db.SaveChanges();
        }

        public Task Observe(Guid deviceId, bool isOn) =>
            _feed.PublishAsync(new DeviceStateSnapshot(deviceId, $"ext-{deviceId:N}", null, Now)
            {
                CanonicalState = new Dictionary<string, string?> { ["light.isOn"] = isOn ? "true" : "false" },
            });

        private static JsonDocument TypedState(Guid deviceId, bool isOn)
        {
            var light = new CanonicalContracts.LightDevice(
                deviceId, $"ext-{deviceId:N}", "Hall light", Online: true, LastUpdateUtc: Now, IsOn: isOn);
            return JsonSerializer.SerializeToDocument(light, light.GetType(), SinkOptions);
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
