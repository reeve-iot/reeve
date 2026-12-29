using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations.Matching;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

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
        private readonly InfrastructureDeviceStateFeed _feed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        private readonly AutomationView _view = new();
        private readonly Queue<AutomationFire> _matched = new();
        private readonly TriggerFeedSubscriber _subscriber;
        private readonly AutomationTriggerMatchGate _gate;
        private readonly AutomationTriggerMatchMode _matchMode;

        private Guid _automationId;
        private Guid _insideDeviceId;
        private Guid _outsideDeviceId;
        private int _runs;

        public int Runs => _runs;

        private Home(ReeveDbContext db, IServiceScopeFactory scopeFactory, AutomationTriggerMatchMode matchMode)
        {
            _db = db;
            _matchMode = matchMode;
            _gate = new AutomationTriggerMatchGate(
                scopeFactory,
                Reeve.Tests.Shared.TestMatchGate.NothingProjected,
                new TriggerStateConditionRegistry([new StateChangeStateCondition(scopeFactory)]),
                Reeve.Tests.Shared.TestMatchGate.NoRemovedDevices, Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance);

            var fires = Substitute.For<IAutomationFires>();
            fires.When(service => service.Enqueue(Arg.Any<AutomationFire>())).Do(call => _matched.Enqueue(call.Arg<AutomationFire>()));
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(Now);
            _subscriber = new TriggerFeedSubscriber(
                _feed, new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
                new AutomationTriggerIndexes(_view, NullLogger<AutomationTriggerIndex>.Instance), fires, clock,
                Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
                NullLogger<TriggerFeedSubscriber>.Instance);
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

            provider.GetService(typeof(DeviceIngestViewCache)).Returns(Reeve.Tests.Shared.HelperContexts.IngestViews(scopeFactory, Substitute.For<Reeve.Application.Abstractions.ISystemClock>()));
            provider.GetService(typeof(Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates))
                .Returns(new Reeve.Tests.Shared.FakeLiveDeviceStates(scopeFactory));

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

            _view.State = AutomationState.Build(
                [new AutomationRow(_automationId, true, Guid.NewGuid(), null, false, Guid.NewGuid(), _matchMode)],
                [.. new[] { insideTrigger, outsideTrigger }.Select(trigger =>
                    new TriggerRow(trigger.Id, _automationId, trigger.TriggerTypeId, trigger.ConfigurationJson, true))]);
            await _subscriber.StartAsync(CancellationToken.None);
        }

        public Task SetInsideAsync(double temperature) => SetAsync(_insideDeviceId, "Inside", temperature);

        public Task SetOutsideAsync(double temperature) => SetAsync(_outsideDeviceId, "Outside", temperature);

        private async Task SetAsync(Guid deviceId, string name, double temperature)
        {
            var device = _db.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .First(d => d.Id == deviceId);
            var state = device.Sources.First().CurrentState!;
            var replaced = state.TypedStateJson!.RootElement.GetRawText();
            var reported = Sensor(deviceId, name, temperature);
            state.Update(JsonDocument.Parse("{}"), Now, Now, TypedState(reported));
            _db.SaveChanges();

            await _feed.PublishAsync(
                new DeviceStateSnapshot(deviceId, $"ext-{deviceId:N}", "{}", Now)
                {
                    CanonicalState = CanonicalCapabilityValueReader.BuildAll(CanonicalDeviceStateReader.From(reported), descriptor: null),
                },
                DeviceStateWriteBuilder.For(true, device.Sources.First().Id, 2, true, replaced, descriptor: null),
                CancellationToken.None);
            while (_matched.TryDequeue(out var fire))
            {
                var subject = await _gate.LoadAsync(fire.AutomationId, CancellationToken.None);
                if (await _gate.AdmitRunAsync(fire, subject, CancellationToken.None) is not null)
                {
                    _runs++;
                }
            }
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

        private Guid SeedSensor(string name, double temperature)
        {
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", "Sensor", "1.0", Now);
            _db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", name, roomId: null, source, Now));
            _db.SaveChanges();
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now, TypedState(Sensor(deviceId, name, temperature))));
            _db.SaveChanges();
            return deviceId;
        }

        private static CanonicalContracts.SensorDevice Sensor(Guid deviceId, string name, double temperature) =>
            new(deviceId, $"ext-{deviceId:N}", name, Online: true, LastUpdateUtc: Now, Temperature: temperature);

        private static JsonDocument TypedState(CanonicalContracts.SensorDevice sensor) =>
            JsonSerializer.SerializeToDocument(sensor, sensor.GetType(), SinkOptions);

        public async ValueTask DisposeAsync()
        {
            await _subscriber.StopAsync(CancellationToken.None);
            await _db.DisposeAsync();
        }
    }
}
