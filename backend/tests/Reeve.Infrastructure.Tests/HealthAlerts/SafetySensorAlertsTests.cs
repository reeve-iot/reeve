using System.Collections.Immutable;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.HealthAlerts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.HealthAlerts;

public sealed class SafetySensorAlertsTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task A_sensor_is_alerted_once_after_ten_minutes_without_a_working_source()
    {
        var home = new Home();
        var sensor = home.Add("Hall smoke", "SmokeCoDetector", "Hall", SourceHealth.Offline);

        await home.PassAsync();
        await home.PassAfterAsync(SafetySensorAlerts.Grace - Second);
        home.Raised.Should().BeEmpty();

        await home.PassAfterAsync(Second);
        await home.PassAfterAsync(Second);

        var raised = home.Raised.Should().ContainSingle().Subject;
        raised.Payload.Message.Should().Be("'Hall smoke' (Hall) is unreachable, so it cannot warn you about smoke or carbon monoxide.");
        raised.Severity.Should().Be(IssueSeverity.Error);
        home.IsOpen(sensor).Should().BeTrue();
    }

    [Fact]
    public async Task A_gas_detector_without_a_room_is_named_alone()
    {
        var home = new Home();
        home.Add("Boiler", "GasDetector", null, SourceHealth.Offline);

        await home.PassAsync();
        await home.PassAfterAsync(SafetySensorAlerts.Grace);

        home.Raised.Should().ContainSingle().Which.Payload.Message.Should()
            .Be("'Boiler' is unreachable, so it cannot warn you about gas.");
    }

    [Theory]
    [InlineData(SourceHealth.Online)]
    [InlineData(SourceHealth.Degraded)]
    public async Task The_alert_clears_when_a_source_works_again(SourceHealth health)
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        home.SetHealth(sensor, health);
        await home.PassAsync();

        home.IsOpen(sensor).Should().BeFalse();
    }

    [Fact]
    public async Task A_return_within_ten_minutes_starts_the_count_anew()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.PassAsync();

        home.SetHealth(sensor, SourceHealth.Online);
        await home.PassAfterAsync(TimeSpan.FromMinutes(9));
        home.SetHealth(sensor, SourceHealth.Offline);
        await home.PassAsync();
        await home.PassAfterAsync(TimeSpan.FromMinutes(9));

        home.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sensor_with_two_sources_is_alerted_only_when_neither_works()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline, SourceHealth.Online);
        await home.PassAsync();
        await home.PassAfterAsync(SafetySensorAlerts.Grace);
        home.Raised.Should().BeEmpty();

        home.SetHealth(sensor, SourceHealth.Offline, SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        home.Raised.Should().ContainSingle();
    }

    [Fact]
    public async Task A_pass_after_a_reset_neither_sends_an_open_alert_again_nor_clears_it()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        home.Alerts.Reset();
        await home.PassAsync();

        home.Raised.Should().ContainSingle();
        home.IsOpen(sensor).Should().BeTrue();
    }

    [Fact]
    public async Task A_reset_starts_the_count_of_a_sensor_without_an_alert_anew()
    {
        var home = new Home();
        home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.PassAsync();

        home.Alerts.Reset();
        await home.PassAfterAsync(SafetySensorAlerts.Grace);

        home.Raised.Should().BeEmpty();
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("retired")]
    [InlineData("other type")]
    public async Task The_alert_clears_when_the_sensor_is_no_longer_one(string change)
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        switch (change)
        {
            case "removed": home.Remove(sensor); break;
            case "retired": home.Change(sensor, row => row with { RetiredAtUtc = Start }); break;
            default: home.Change(sensor, row => row with { DeviceType = "Sensor" }); break;
        }

        await home.PassAsync();

        home.IsOpen(sensor).Should().BeFalse();
    }

    [Fact]
    public async Task A_renamed_sensor_updates_the_text_of_its_open_alert()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", "Hall", SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        home.Change(sensor, row => row with { RoomName = "Kitchen" });
        await home.PassAsync();

        home.Raised.Should().HaveCount(2);
        home.Raised[1].Payload.Message.Should().Contain("(Kitchen)");
        home.Raised[1].Fingerprint.Hash.Should().Be(home.Raised[0].Fingerprint.Hash);
    }

    [Fact]
    public async Task A_sensor_of_a_disabled_plugin_raises_nothing()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        home.Disable(sensor);

        await home.PassAsync();
        await home.PassAfterAsync(SafetySensorAlerts.Grace);

        home.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabling_the_plugin_resolves_an_open_alert()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.RaiseAfterGraceAsync();

        home.Disable(sensor);
        await home.PassAsync();

        home.IsOpen(sensor).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void A_sensor_counts_while_the_plugin_of_any_source_is_enabled(bool first, bool second, bool counts)
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var instances = PluginInstanceState.Build([(one, "a", first, 0, "One"), (two, "b", second, 0, "Two")], null);
        ImmutableArray<SourceRecord> sources =
        [
            new(Guid.NewGuid(), one, "a", 0, "SmokeCoDetector"),
            new(Guid.NewGuid(), two, "b", 1, "SmokeCoDetector"),
        ];

        SafetySensorAlerts.CountsForAlert(sources, instances).Should().Be(counts);
    }

    [Fact]
    public async Task A_failed_read_keeps_the_count()
    {
        var home = new Home();
        var sensor = home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);
        await home.PassAsync();

        home.FailReads(sensor, fail: true);
        home.Now += SafetySensorAlerts.Grace;
        await home.Awaiting(value => value.PassAsync()).Should().ThrowAsync<InvalidOperationException>();
        home.Raised.Should().BeEmpty();

        home.FailReads(sensor, fail: false);
        await home.PassAsync();

        home.Raised.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_pass_does_nothing_until_the_state_is_loaded(bool devicesLoaded, bool alertsLoaded)
    {
        var home = new Home(devicesLoaded, alertsLoaded);
        home.Add("Smoke", "SmokeCoDetector", null, SourceHealth.Offline);

        await home.PassAsync();
        await home.PassAfterAsync(SafetySensorAlerts.Grace);

        home.Raised.Should().BeEmpty();
    }

    private sealed class Home
    {
        private readonly Dictionary<Guid, DeviceRow> rows = [];
        private readonly Dictionary<Guid, SourceHealth[]> health = [];
        private readonly Dictionary<Guid, bool> enabled = [];
        private readonly Dictionary<string, OpenAlert> open = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> failing = [];
        private readonly FakeConfigView<DeviceState> devices = new();
        private readonly FakeConfigView<OpenAlertState> openAlerts = new();
        private readonly FakeConfigView<PluginConfig> plugins = new();
        private readonly IAlertRegistry registry = Substitute.For<IAlertRegistry>();
        private readonly DeviceIngestViewCache views;
        private readonly bool devicesLoaded;
        private readonly bool alertsLoaded;

        public Home(bool devicesLoaded = true, bool alertsLoaded = true)
        {
            this.devicesLoaded = devicesLoaded;
            this.alertsLoaded = alertsLoaded;
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => Now);
            var bus = Substitute.For<IClusterBus>();
            views = new DeviceIngestViewCache(
                (id, _) => failing.Contains(id)
                    ? Task.FromException<DeviceIngestView?>(new InvalidOperationException("no database"))
                    : Task.FromResult(ViewOf(id)),
                clock, bus, new DeviceIngestViewPending(), devices);
            Alerts = new SafetySensorAlerts(devices, openAlerts, plugins, views, clock);
            registry.When(x => x.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>()))
                .Do(call => Record(call.Arg<AlertRaiseRequest>()));
            registry.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    open.Remove(call.Arg<string>());
                    PublishAlerts();
                    return Task.FromResult(true);
                });
            PublishAlerts();
        }

        public DateTimeOffset Now { get; set; } = Start;

        public SafetySensorAlerts Alerts { get; }

        public List<AlertRaiseRequest> Raised { get; } = [];

        public Guid Add(string name, string type, string? room, params SourceHealth[] sources)
        {
            var id = Guid.NewGuid();
            var records = sources.Select((_, index) =>
            {
                var instance = Guid.NewGuid();
                enabled[instance] = true;
                return new SourceRow(Guid.NewGuid(), instance, $"source-{index}", index, type);
            }).ToList();
            rows[id] = new DeviceRow(id, name, type, null, records, RoomName: room);
            health[id] = sources;
            Publish();
            return id;
        }

        public void SetHealth(Guid id, params SourceHealth[] sources)
        {
            health[id] = sources;
            views.Invalidate([id]);
        }

        public void Change(Guid id, Func<DeviceRow, DeviceRow> change)
        {
            rows[id] = change(rows[id]);
            Publish();
        }

        public void Remove(Guid id)
        {
            rows.Remove(id);
            Publish();
        }

        public void Disable(Guid id)
        {
            foreach (var source in rows[id].Sources)
            {
                enabled[source.PluginInstanceId] = false;
            }

            Publish();
        }

        public void FailReads(Guid id, bool fail)
        {
            if (fail)
            {
                failing.Add(id);
            }
            else
            {
                failing.Remove(id);
            }

            views.Invalidate([id]);
        }

        public Task PassAsync() => Alerts.RunAsync(registry, CancellationToken.None);

        public Task PassAfterAsync(TimeSpan time)
        {
            Now += time;
            return PassAsync();
        }

        public async Task RaiseAfterGraceAsync()
        {
            await PassAsync();
            await PassAfterAsync(SafetySensorAlerts.Grace);
        }

        public bool IsOpen(Guid id) =>
            open.Values.Any(alert => alert.Alert.Parameters["deviceId"] == id.ToString("D"));

        private DeviceIngestView? ViewOf(Guid id)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                return null;
            }

            var sources = row.Sources
                .Select((source, index) => new DeviceSourceFacts(
                    source.Id, source.PluginInstanceId, source.ExternalId, source.DeviceType, health[id][index], index, null))
                .ToList();
            var active = sources.FirstOrDefault(source => source.Health != SourceHealth.Offline);
            return new DeviceIngestView
            {
                Id = id,
                DeviceType = row.DeviceType,
                RetiredAtUtc = null,
                FreshnessTtlSecondsOverride = null,
                Sources = sources,
                ActiveSource = active,
                OutboundActiveDescriptor = null,
            };
        }

        private void Publish()
        {
            if (devicesLoaded)
            {
                devices.Publish(DeviceState.Load([.. rows.Values], devices.TryGet()));
            }

            plugins.Publish(new PluginConfig(
                1, PluginInstanceState.Build(enabled.Select(pair => (pair.Key, "plugin", pair.Value, 0L, "Plugin")), null),
                null!, null!, null!, null!));
        }

        private void Record(AlertRaiseRequest request)
        {
            Raised.Add(request);
            var parameters = rows.Keys.Select(id => id.ToString("D"))
                .Single(id => AlertFingerprint.Create(
                    AlertKindCatalog.All[SafetySensorAlerts.Code],
                    new Dictionary<string, string?> { ["deviceId"] = id }).Hash == request.Fingerprint.Hash);
            open[request.Fingerprint.Hash] = new OpenAlert(
                new OpenAlertRef(
                    request.Fingerprint.Hash, SafetySensorAlerts.Code,
                    new Dictionary<string, string> { ["deviceId"] = parameters }, null, request.Payload.Message),
                true, AlertState.Open);
            PublishAlerts();
        }

        private void PublishAlerts()
        {
            if (alertsLoaded)
            {
                openAlerts.Publish(new OpenAlertState(open.Values, null, 0));
            }
        }
    }
}
