using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Tests.Shared;
using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;
using LightDevice = Reeve.Contracts.Devices.Canonical.LightDevice;
using SmokeCoDetectorDevice = Reeve.Contracts.Devices.Canonical.SmokeCoDetectorDevice;
using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class ActiveSourceSwitchesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_switch_reaches_the_typed_feed_and_the_helper_with_the_new_source()
    {
        await using var home = new SwitchHome();
        var (deviceId, backupSourceId) = await SwitchedToBackupAsync(home.Provider);
        var helperId = home.Depend(deviceId);

        await home.Switches.AnnounceAsync([deviceId]);

        home.Fed.Should().Equal(backupSourceId);
        home.Requests.RequestedAfterSwitch.Should().Equal(helperId);
    }

    [Fact]
    public async Task One_announcement_feeds_only_the_devices_whose_state_no_report_has_carried()
    {
        await using var home = new SwitchHome();
        var reported = await SwitchedToBackupAsync(home.Provider);
        var quiet = await SwitchedToBackupAsync(home.Provider);
        var reportedHelper = home.Depend(reported.DeviceId);

        await home.Switches.AnnounceAsync([reported.DeviceId, quiet.DeviceId], new HashSet<Guid> { reported.DeviceId });

        home.Fed.Should().Equal(quiet.BackupSourceId);
        home.Requests.RequestedAfterSwitch.Should().Equal(reportedHelper);
    }

    [Fact]
    public async Task A_device_whose_state_a_report_carried_and_no_helper_reads_is_not_read()
    {
        await using var home = new SwitchHome();
        var (deviceId, _) = await SwitchedToBackupAsync(home.Provider);

        await home.Switches.AnnounceAsync([deviceId], new HashSet<Guid> { deviceId });

        home.Live.Reads.Should().BeEmpty();
        home.Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task Waiting_switches_of_one_batch_are_announced_without_those_of_a_later_one()
    {
        var announced = new RecordingSourceSwitches();
        await using var provider = new ServiceCollection().AddSingleton<IActiveSourceSwitches>(announced).BuildServiceProvider();
        var waiting = new WaitingSourceSwitches(
            Guid.NewGuid(), provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger.Instance);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        waiting.Add(first, statePublished: true);
        waiting.Add(second, statePublished: false);

        await waiting.AnnounceAsync([first], CancellationToken.None);

        announced.Announced.Should().Equal(first);
        announced.AlreadyFed.Should().Equal(first);
        await waiting.AnnounceLeftAsync(TimeSpan.FromSeconds(30));
        announced.Announced.Should().Equal(first, second);
        announced.AlreadyFed.Should().Equal(first);
    }

    [Fact]
    public async Task What_is_left_at_a_stop_is_fed_although_its_report_was_queued()
    {
        var announced = new RecordingSourceSwitches();
        await using var provider = new ServiceCollection().AddSingleton<IActiveSourceSwitches>(announced).BuildServiceProvider();
        var waiting = new WaitingSourceSwitches(
            Guid.NewGuid(), provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger.Instance);
        var device = Guid.NewGuid();
        waiting.Add(device, statePublished: true);

        await waiting.AnnounceLeftAsync(TimeSpan.FromSeconds(30));

        announced.Announced.Should().Equal(device);
        announced.AlreadyFed.Should().BeEmpty();
    }

    private sealed class SwitchHome : IAsyncDisposable
    {
        private readonly HelperGraphTestState graph = new();
        private readonly ConcurrentQueue<Guid> fed = new();

        public SwitchHome()
        {
            var database = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
            Provider = services.BuildServiceProvider();
            var scopes = Provider.GetRequiredService<IServiceScopeFactory>();
            var clock = new TestClock(Now);
            Live = new FakeLiveDeviceStates(scopes);
            var typedFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
            typedFeed.SubscribeCanonical((_, _, stamp, _) =>
            {
                fed.Enqueue(stamp.SourceId);
                return Task.CompletedTask;
            });
            Switches = new ActiveSourceSwitches(
                new DeviceIngestViewCache(scopes, clock, new FakeDeviceView()), Live, typedFeed,
                graph.Graphs, Requests, TestHelperMetrics.Create(), clock,
                Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
                NullLogger<ActiveSourceSwitches>.Instance);
        }

        public ServiceProvider Provider { get; }

        public FakeLiveDeviceStates Live { get; }

        public RecordingHelperRequests Requests { get; } = new();

        public ActiveSourceSwitches Switches { get; }

        public IEnumerable<Guid> Fed => fed;

        public Guid Depend(Guid deviceId)
        {
            var helperId = Guid.NewGuid();
            graph.Name(deviceId, "Lamp");
            graph.SetDependencies(helperId, [$"deviceRaw:{deviceId:N}"]);
            return helperId;
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static async Task<(Guid DeviceId, Guid BackupSourceId)> SwitchedToBackupAsync(IServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instanceId = Guid.NewGuid();
        var main = new DeviceSource(instanceId, "lamp-main", "Light", null, Now);
        var backup = new DeviceSource(instanceId, "lamp-backup", "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, main, Now);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Online, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Online, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.AddRange(StateOf(main), StateOf(backup));
        await db.SaveChangesAsync();
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, Now);
        await db.SaveChangesAsync();
        device.ActiveSourceId.Should().Be(backup.Id);
        return (device.Id, backup.Id);
    }

    private static DeviceCurrentState StateOf(DeviceSource source)
    {
        var state = new LightDevice(Guid.NewGuid(), source.ExternalId, "Lamp", Online: true, Now, IsOn: true, Brightness: 50);
        return new DeviceCurrentState(
            source.Id, JsonDocument.Parse("{}"), Now, Now,
            JsonSerializer.SerializeToDocument(state, JsonSerializerOptions.Web));
    }
}
