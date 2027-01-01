using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceSilenceWatchTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private static readonly TimeSpan Silence = new AutomationFreshnessOptions().SilentAfter;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static DateTimeOffset Stored => DeviceRows.Start;

    [Fact]
    public async Task A_device_is_announced_once_just_after_a_day_without_a_report()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        await rig.StartAsync();

        await rig.PassAtAsync(Stored + Silence - Second);
        await rig.PassAtAsync(Stored + Silence);
        rig.Sent.Should().BeEmpty();

        await rig.PassAtAsync(Stored + Silence + Second);

        var message = rig.Sent.Should().ContainSingle().Which;
        message.DeviceId.Should().Be(device.DeviceId);
        message.Silent.Should().BeTrue();
        message.CapturedAtUtc.Should().Be(Stored);
        message.LastSeenAtUtc.Should().Be(Stored);
        message.DeviceSourceId.Should().Be(device.SourceId);
        message.CanonicalState.Should().ContainKey("light.isOn");

        await rig.PassAtAsync(Stored + Silence + TimeSpan.FromMinutes(1));
        await rig.PassAtAsync(Stored + Silence * 3);
        rig.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_report_takes_the_silence_back_and_the_next_one_is_announced_again()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        await rig.StartAsync();
        await rig.PassAtAsync(Stored + Silence + Second);
        var reported = Stored + Silence + TimeSpan.FromHours(1);

        await rig.ReportAsync(device, reported);
        await rig.PassAtAsync(reported + Second);
        await rig.PassAtAsync(reported + Silence + Second);

        rig.Sent.Select(message => (message.Silent, message.CapturedAtUtc)).Should().Equal(
            (true, Stored), (false, reported), (true, reported));
    }

    [Fact]
    public async Task A_report_that_arrives_between_the_read_and_the_send_is_put_right_by_the_next_pass()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        await rig.StartAsync();
        var reported = Stored + Silence + Second;
        rig.AfterNextRead = () => rig.ReportAsync(device, reported);

        await rig.PassAtAsync(reported);
        await rig.PassAtAsync(reported + TimeSpan.FromMinutes(1));

        rig.Sent.Select(message => (message.Silent, message.CapturedAtUtc)).Should().Equal((true, Stored), (false, reported));
    }

    [Fact]
    public async Task After_a_restart_one_statement_reads_the_report_times_and_only_the_silent_devices_are_asked()
    {
        await using var rig = new Rig(world);
        var quiet = await rig.SeedAsync("sensor");
        var heard = await rig.SeedAsync("sensor");
        var now = Stored + TimeSpan.FromDays(2);
        await rig.ReportAsync(heard, now - TimeSpan.FromHours(1));
        await world.Writer.FlushAsync(CancellationToken.None);
        await rig.ReloadAsync();
        rig.Clock.UtcNow = now;
        var statements = world.Commands.Count;

        await rig.Watch.RunAsync(CancellationToken.None);

        (world.Commands.Count - statements).Should().Be(2);
        rig.Reads.Should().Be(1);
        rig.Sent.Should().ContainSingle().Which.DeviceId.Should().Be(quiet.DeviceId);

        await rig.PassAtAsync(now + TimeSpan.FromHours(23) + Second);

        rig.Sent.Select(message => message.DeviceId).Should().Equal(quiet.DeviceId, heard.DeviceId);
    }

    [Fact]
    public async Task A_home_whose_devices_report_costs_no_statement_and_one_read_a_device_a_day()
    {
        await using var rig = new Rig(world);
        var devices = new[] { await rig.SeedAsync("sensor"), await rig.SeedAsync("sensor"), await rig.SeedAsync("sensor") };
        foreach (var device in devices)
        {
            await rig.ReportAsync(device, Stored);
        }

        await rig.StartAsync();
        var statements = (world.Commands.Count, world.SiloCommands.Count);

        for (var hour = 1; hour <= 72; hour++)
        {
            if (hour % 12 == 0)
            {
                foreach (var device in devices)
                {
                    await rig.ReportAsync(device, Stored.AddHours(hour));
                }
            }

            await rig.PassAtAsync(Stored.AddHours(hour));
        }

        (world.Commands.Count, world.SiloCommands.Count).Should().Be(statements);
        rig.Reads.Should().BeLessThanOrEqualTo(devices.Length * 4);
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_detector_is_judged_only_while_it_has_its_own_window()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("SmokeCoDetector");
        await rig.StartAsync();
        var later = Stored + TimeSpan.FromDays(3);
        await rig.PassAtAsync(later);
        rig.Sent.Should().BeEmpty();

        await rig.ChangeAsync(device, window: 3600);
        await rig.PassAtAsync(later + Second);
        await rig.ChangeAsync(device, window: null);
        await rig.PassAtAsync(later + Second * 2);
        await rig.PassAtAsync(later + Silence * 2);

        rig.Sent.Select(message => message.Silent).Should().Equal(true, false);
    }

    [Fact]
    public async Task A_cleared_window_is_announced_even_when_the_watch_never_said_silent()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("GasDetector", window: 3600);
        await rig.StartAsync();

        await rig.ChangeAsync(device, window: null);
        await rig.PassAtAsync(Stored + Second);

        rig.Sent.Should().ContainSingle().Which.Silent.Should().BeFalse();
    }

    [Fact]
    public async Task A_rename_sends_nothing()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        await rig.StartAsync();

        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.FindAsync(device.DeviceId);
            database.Entry(logical!).Property(entity => entity.FriendlyName).CurrentValue = "Renamed";
            await database.SaveChangesAsync();
        }

        await rig.ReloadAsync();
        await rig.PassAtAsync(Stored + Second);

        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_of_the_sources_sends_the_current_message_once()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        await rig.StartAsync();
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == device.DeviceId);
            var source = new DeviceSource(device.PluginInstanceId, Guid.NewGuid().ToString("N"), "sensor", "1.0", DeviceRows.Start);
            logical.AttachSource(source, DeviceRows.Start);
            database.DeviceSources.Add(source);
            await database.SaveChangesAsync();
        }

        await rig.ReloadAsync();
        await rig.PassAtAsync(Stored + Second);
        await rig.PassAtAsync(Stored + Second * 2);

        var message = rig.Sent.Should().ContainSingle().Which;
        message.Silent.Should().BeFalse();
        message.DeviceSourceId.Should().Be(device.SourceId);
    }

    [Fact]
    public async Task A_quiet_second_source_that_takes_over_is_announced_when_its_day_has_passed()
    {
        await using var rig = new Rig(world);
        var device = await rig.SeedAsync("sensor");
        Guid standby;
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == device.DeviceId);
            var source = new DeviceSource(device.PluginInstanceId, Guid.NewGuid().ToString("N"), "sensor", "1.0", DeviceRows.Start);
            logical.AttachSource(source, DeviceRows.Start);
            logical.RecordSourceHealth(source.Id, SourceHealth.Online, DeviceRows.Start);
            database.DeviceSources.Add(source);
            database.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, DeviceRows.Start, DeviceRows.Start));
            await database.SaveChangesAsync();
            standby = source.Id;
        }

        await rig.ReportAsync(device, Stored.AddHours(10));
        await rig.StartAsync();
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == device.DeviceId);
            logical.RecordSourceHealth(device.SourceId, SourceHealth.Offline, DeviceRows.Start);
            await database.SaveChangesAsync();
        }

        rig.Views.Invalidate([device.DeviceId]);
        await rig.PassAtAsync(Stored + Silence + Second);

        var message = rig.Sent.Should().ContainSingle().Which;
        message.Silent.Should().BeTrue();
        message.DeviceSourceId.Should().Be(standby);
    }

    [Fact]
    public async Task A_retired_or_deleted_device_is_neither_read_nor_announced()
    {
        await using var rig = new Rig(world);
        var retired = await rig.SeedAsync("sensor");
        var deleted = await rig.SeedAsync("sensor");
        await rig.StartAsync();
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.FindAsync(retired.DeviceId);
            database.Entry(logical!).Property(entity => entity.RetiredAtUtc).CurrentValue = DeviceRows.Start;
            await database.SaveChangesAsync();
            await database.LogicalDevices.Where(found => found.Id == deleted.DeviceId).ExecuteDeleteAsync();
        }

        await rig.ReloadAsync();
        await rig.PassAtAsync(Stored + Silence + Second);

        rig.Reads.Should().Be(0);
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_with_no_working_source_is_not_silent()
    {
        await using var rig = new Rig(world);
        await rig.SeedAsync("sensor", health: SourceHealth.Offline);
        await rig.StartAsync();

        await rig.PassAtAsync(Stored + Silence + Second);

        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_that_could_not_be_sent_is_sent_at_the_next_pass()
    {
        await using var rig = new Rig(world);
        await rig.SeedAsync("sensor");
        await rig.StartAsync();
        rig.SendFails = true;
        await rig.PassAtAsync(Stored + Silence + Second);
        rig.SendFails = false;

        await rig.PassAtAsync(Stored + Silence + TimeSpan.FromMinutes(1));
        await rig.PassAtAsync(Stored + Silence + TimeSpan.FromMinutes(2));

        rig.Sent.Should().ContainSingle().Which.Silent.Should().BeTrue();
    }

    [Fact]
    public async Task A_device_whose_grain_does_not_answer_does_not_hold_up_the_others()
    {
        await using var rig = new Rig(world);
        var broken = await rig.SeedAsync("sensor");
        var working = await rig.SeedAsync("sensor");
        await rig.StartAsync();
        rig.Unanswered = broken.DeviceId;

        await rig.PassAtAsync(Stored + Silence + Second);
        rig.Sent.Should().ContainSingle().Which.DeviceId.Should().Be(working.DeviceId);

        rig.Unanswered = null;
        await rig.PassAtAsync(Stored + Silence + TimeSpan.FromMinutes(1));
        rig.Sent.Select(message => message.DeviceId).Should().Equal(working.DeviceId, broken.DeviceId);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly LiveDeviceWorld world;
        private readonly ServiceProvider services;
        private readonly SettableConfigView<DeviceState> devices = new();
        private readonly List<Guid> seeded = [];
        private int reads;

        public Rig(LiveDeviceWorld world)
        {
            this.world = world;
            var states = Substitute.For<ILiveDeviceStates>();
            states.ReadAsync(Arg.Any<IReadOnlyCollection<AskedDevice>>(), Arg.Any<CancellationToken>())
                .Returns(call => ReadAsync(call.Arg<IReadOnlyCollection<AskedDevice>>()));
            var notifier = Substitute.For<IDeviceRealtimeNotifier>();
            notifier.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (SendFails)
                    {
                        throw new InvalidOperationException("no hub");
                    }

                    lock (Sent)
                    {
                        Sent.Add(call.Arg<DeviceStateChangedEvent>());
                    }

                    return Task.CompletedTask;
                });
            services = world.Services(states, more =>
            {
                more.AddSingleton(notifier);
            });
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            Views = new DeviceIngestViewCache(
                scopes, Clock, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(), new DeviceIngestViewPending(), devices);
            Watch = new DeviceSilenceWatch(
                devices, Views, states, Clock, Options.Create(new AutomationFreshnessOptions()), scopes,
                NullLogger<DeviceSilenceWatch>.Instance);
        }

        public TestClock Clock { get; } = new(DeviceRows.Start);

        public DeviceIngestViewCache Views { get; }

        public DeviceSilenceWatch Watch { get; }

        public List<DeviceStateChangedEvent> Sent { get; } = [];

        public bool SendFails { get; set; }

        public Guid? Unanswered { get; set; }

        public Func<Task>? AfterNextRead { get; set; }

        public int Reads => Volatile.Read(ref reads);

        public async Task<SeededDevice> SeedAsync(string type, int? window = null, SourceHealth health = SourceHealth.Online)
        {
            var device = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor(), health: health);
            seeded.Add(device.DeviceId);
            await SetAsync(device, type, window);
            return device;
        }

        public async Task ChangeAsync(SeededDevice device, int? window)
        {
            await using var database = world.Database();
            var logical = await database.LogicalDevices.FindAsync(device.DeviceId);
            database.Entry(logical!).Property(entity => entity.FreshnessTtlSecondsOverride).CurrentValue = window;
            await database.SaveChangesAsync();
            await ReloadAsync();
        }

        public async Task ReloadAsync()
        {
            await using var database = world.Database();
            var rows = await DeviceStateLoader.LoadAsync(database, CancellationToken.None);
            devices.Set(DeviceState.Load([.. rows.Where(row => seeded.Contains(row.Id))], devices.TryGet()));
        }

        public async Task StartAsync()
        {
            await ReloadAsync();
            await PassAtAsync(Clock.UtcNow);
        }

        public async Task PassAtAsync(DateTimeOffset now)
        {
            Clock.UtcNow = now;
            await Watch.RunAsync(CancellationToken.None);
        }

        public async Task ReportAsync(SeededDevice device, DateTimeOffset at) =>
            await world.Grain(device.DeviceId).ReportAsync(
                [new DeviceReport(device.SourceId, null, LiveDeviceWorld.Json(TestLamps.Light()), at, null, [])]);

        public async ValueTask DisposeAsync()
        {
            Views.Dispose();
            await services.DisposeAsync();
        }

        private async Task SetAsync(SeededDevice device, string type, int? window)
        {
            await using var database = world.Database();
            var logical = await database.LogicalDevices.FindAsync(device.DeviceId);
            database.Entry(logical!).Property(entity => entity.DeviceType).CurrentValue = type;
            database.Entry(logical!).Property(entity => entity.FreshnessTtlSecondsOverride).CurrentValue = window;
            await database.SaveChangesAsync();
        }

        private async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(IReadOnlyCollection<AskedDevice> asked)
        {
            if (asked.Any(device => device.LogicalDeviceId == Unanswered))
            {
                throw new TimeoutException("no grain answers");
            }

            Interlocked.Increment(ref reads);
            var readings = await world.States.ReadAsync(asked, CancellationToken.None);
            var after = AfterNextRead;
            AfterNextRead = null;
            if (after is not null)
            {
                await after();
            }

            return readings;
        }
    }
}
