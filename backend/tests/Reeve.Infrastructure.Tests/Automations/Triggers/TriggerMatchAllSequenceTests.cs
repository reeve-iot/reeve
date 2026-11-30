using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class TriggerMatchAllSequenceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task The_run_starts_when_the_second_of_two_thresholds_crosses()
    {
        await using var home = Home.Create();
        await home.ArmAsync(inside: 21, outside: 11);

        await home.SetInsideAsync(19.9);
        home.Runs.Should().Be(0);

        await home.SetOutsideAsync(9.9);
        home.Runs.Should().Be(1);
    }

    [Fact]
    public async Task The_arrival_order_does_not_matter()
    {
        await using var home = Home.Create();
        await home.ArmAsync(inside: 21, outside: 11);

        await home.SetOutsideAsync(9.9);
        home.Runs.Should().Be(0);

        await home.SetInsideAsync(19.9);
        home.Runs.Should().Be(1);
    }

    [Fact]
    public async Task Drifting_further_past_both_thresholds_does_not_run_again()
    {
        await using var home = Home.Create();
        await home.ArmAsync(inside: 21, outside: 11);

        await home.SetInsideAsync(19.9);
        await home.SetOutsideAsync(9.9);
        home.Runs.Should().Be(1);

        await home.SetInsideAsync(19.8);
        await home.SetInsideAsync(15);
        await home.SetOutsideAsync(2);
        home.Runs.Should().Be(1);
    }

    [Fact]
    public async Task Leaving_and_re_entering_a_predicate_runs_again()
    {
        await using var home = Home.Create();
        await home.ArmAsync(inside: 21, outside: 11);

        await home.SetInsideAsync(19.9);
        await home.SetOutsideAsync(9.9);
        home.Runs.Should().Be(1);

        await home.SetInsideAsync(22);
        home.Runs.Should().Be(1);
        await home.SetInsideAsync(19.5);
        home.Runs.Should().Be(2);
    }

    [Fact]
    public async Task An_any_match_automation_runs_on_the_first_crossing()
    {
        await using var home = Home.Create(AutomationTriggerMatchMode.Any);
        await home.ArmAsync(inside: 21, outside: 11);

        await home.SetInsideAsync(19.9);
        home.Runs.Should().Be(1);
    }

    private sealed class Home : IAsyncDisposable
    {
        private const string InsideKey = "sensor.temperature";

        private readonly ReeveDbContext _db;
        private readonly Feed _feed = new();
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly AutomationTriggerMatchGate _gate;
        private readonly AutomationTriggerMatchMode _matchMode;
        private readonly List<ITriggerPlugin> _plugins = [];

        private Guid _automationId;
        private Guid _insideDeviceId;
        private Guid _outsideDeviceId;
        private int _runs;

        public int Runs => _runs;

        private Home(ReeveDbContext db, IServiceScopeFactory scopeFactory, AutomationTriggerMatchMode matchMode)
        {
            _db = db;
            _scopeFactory = scopeFactory;
            _matchMode = matchMode;
            _gate = new AutomationTriggerMatchGate(
                scopeFactory,
                new TriggerStateConditionRegistry([new StateChangeStateCondition(scopeFactory)]),
                Reeve.Tests.Shared.TestTriggerSync.NoRemovedDevices, Reeve.Tests.Shared.TestTriggerSync.EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance);
        }

        public static Home Create(AutomationTriggerMatchMode matchMode = AutomationTriggerMatchMode.All)
        {
            var db = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            provider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            return new Home(db, scopeFactory, matchMode);
        }

        public async Task ArmAsync(double inside, double outside)
        {
            _insideDeviceId = SeedSensor("Inside", inside);
            _outsideDeviceId = SeedSensor("Outside", outside);

            _automationId = Guid.NewGuid();
            _db.Automations.Add(new Automation(
                _automationId, "Heating", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), Now,
                folderId: null, triggerMatchMode: _matchMode));

            var insideTrigger = AddTrigger(_insideDeviceId, "lt", "20");
            var outsideTrigger = AddTrigger(_outsideDeviceId, "lt", "10");
            _db.SaveChanges();

            await StartPluginAsync(insideTrigger);
            await StartPluginAsync(outsideTrigger);

            await _feed.PublishAsync(Snapshot(_insideDeviceId));
            await _feed.PublishAsync(Snapshot(_outsideDeviceId));
        }

        public Task SetInsideAsync(double temperature) => SetAsync(_insideDeviceId, "Inside", temperature);

        public Task SetOutsideAsync(double temperature) => SetAsync(_outsideDeviceId, "Outside", temperature);

        private async Task SetAsync(Guid deviceId, string name, double temperature)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == deviceId);
            device.Sources.First().CurrentState!.Update(
                JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, name, temperature));
            _db.SaveChanges();

            await _feed.PublishAsync(Snapshot(deviceId));
        }

        private AutomationTrigger AddTrigger(Guid deviceId, string @operator, string toValue)
        {
            var configurationJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["deviceId"] = deviceId.ToString(),
                ["canonicalCapabilityKey"] = InsideKey,
                ["operator"] = @operator,
                ["toValue"] = toValue,
            });

            var trigger = new AutomationTrigger(Guid.NewGuid(), _automationId, "StateChange", configurationJson, true, Now);
            _db.AutomationTriggers.Add(trigger);
            return trigger;
        }

        private async Task StartPluginAsync(AutomationTrigger trigger)
        {
            var config = TriggerSyncRunner.ParseTriggerConfiguration(trigger.ConfigurationJson);
            var plugin = new StateChangeTriggerPluginFactory(_feed, _scopeFactory).Create(config);
            var triggerId = trigger.Id;
            var identity = new ArmedTriggerIdentity(trigger.TriggerTypeId, trigger.ConfigurationJson);
            var lastKnown = new AutomationRunParameters(Guid.NewGuid(), null, false);

            var context = new TriggerContext(Guid.NewGuid(), async (_, _, ct) =>
            {
                if (await _gate.AdmitRunAsync(_automationId, triggerId, identity, lastKnown, ct) is not null)
                {
                    Interlocked.Increment(ref _runs);
                }
            });

            await plugin.StartAsync(context, CancellationToken.None);
            _plugins.Add(plugin);
        }

        private Guid SeedSensor(string name, double temperature)
        {
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", "Sensor", "1.0", Now);
            _db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", name, roomId: null, source, Now));
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, TypedState(deviceId, name, temperature)));
            _db.SaveChanges();
            return deviceId;
        }

        private static DeviceStateSnapshot Snapshot(Guid deviceId) =>
            new(deviceId, $"ext-{deviceId:N}", "{}", Now);

        private static JsonDocument TypedState(Guid deviceId, string name, double temperature)
        {
            var sensor = new CanonicalContracts.SensorDevice(
                deviceId, $"ext-{deviceId:N}", name, Online: true, LastUpdateUtc: Now, Temperature: temperature);
            return JsonSerializer.SerializeToDocument(sensor, sensor.GetType(), SinkOptions);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var plugin in _plugins)
            {
                await plugin.DisposeAsync();
            }

            await _db.DisposeAsync();
        }
    }

    private sealed class Feed : IDeviceStateFeed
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
