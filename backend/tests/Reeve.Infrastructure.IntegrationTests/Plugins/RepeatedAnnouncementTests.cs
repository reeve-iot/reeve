using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class RepeatedAnnouncementTests(ITestOutputHelper output)
{
    private const string Own = "own";
    private const string Peer = "peer";
    private const string Spare = "spare";

    private static readonly Dictionary<string, Func<Setting, AnnouncementReplica, Task>> Changes = new(StringComparer.Ordinal)
    {
        ["the device is renamed"] = (home, replica) => replica.ChangeAsync(async db => (await home.DeviceAsync(db)).Rename("Reading corner", home.Now)),
        ["the source reported another name"] = (home, replica) => replica.ChangeAsync(async db =>
            (await home.DeviceAsync(db)).RecordSourceReportedName(home.OwnSource, "Another name", home.Now)),
        ["the source is recorded offline"] = (home, replica) => replica.ChangeAsync(async db =>
            (await home.DeviceAsync(db)).RecordSourceHealth(home.OwnSource, SourceHealth.Offline, home.Now)),
        ["the host records an outage of the plugin"] = (home, replica) => replica.RecordOutageAsync(home.Home.Instance),
        ["the freshness limit changes"] = (home, replica) => replica.ChangeAsync(async db =>
            (await home.DeviceAsync(db)).SetFreshnessTtlSecondsOverride(90, home.Now)),
        ["the failover policy changes"] = (home, replica) => replica.ChangeAsync(async db =>
            (await home.DeviceAsync(db)).SetFailoverPolicy(FailoverPolicy.Sticky, home.Now)),
        ["the priorities change"] = (home, replica) => replica.ChangeAsync(async db =>
            (await home.DeviceAsync(db)).ReorderPriorities([home.PeerSource, home.OwnSource], home.Now)),
        ["a channel gets a label"] = (home, replica) => replica.ChangeAsync(db =>
        {
            db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), home.Device, "light.isOn", 0, "Left"));
            return Task.CompletedTask;
        }),
        ["a finding about the device opens"] = (home, replica) => replica.ChangeAsync(db =>
        {
            db.DeviceModelFindings.Add(new DeviceModelFinding(
                Guid.NewGuid(), home.Device, "scene", Guid.NewGuid(), "action", "capability-missing", "Gone", FindingSeverity.Warning, null, home.Now));
            return Task.CompletedTask;
        }),
        ["the source is detached"] = (home, replica) => replica.ManageAsync(service => service.DetachSourceAsync(home.Device, home.OwnSource)),
        ["another device is merged in"] = (home, replica) => replica.ManageAsync(service => service.MergeAsync(home.Device, home.SpareDevice)),
        ["the device is merged away"] = (home, replica) => replica.ManageAsync(service => service.MergeAsync(home.SpareDevice, home.Device)),
        ["the source is removed"] = (home, replica) => replica.Connect(home.Home.Instance).DeviceRemovedAsync(Own, CancellationToken.None),
        ["the device is removed"] = (home, replica) => replica.ManageAsync(service => service.RemoveAsync(home.Device)),
        ["the source is described anew"] = (home, replica) => replica.Connect(home.Home.Instance).DeviceCapabilitiesChangedAsync(
            Own,
            CanonicalAvailability.For(DeviceType.Light).Toggle("light.isOn", controllable: false).Build(),
            CancellationToken.None),
        ["the other source is described anew"] = (home, replica) => replica.Connect(home.Home.PeerInstance).DeviceDiscoveredAsync(
            AnnouncementHome.Lamp(Peer, dimmable: true), CancellationToken.None),
        ["the plugin announced it differently"] = (home, replica) => replica.Connect(home.Home.Instance).DeviceDiscoveredAsync(
            AnnouncementHome.Lamp(Own, "Announced differently"), CancellationToken.None),
    };

    public static TheoryData<string, bool> ChangesOnEitherReplica
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var change in Changes.Keys)
            {
                data.Add(change, false);
                data.Add(change, true);
            }

            return data;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task Devices_announced_again_without_a_change_cost_no_statement(int devices)
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        var lamps = Enumerable.Range(0, devices).Select(number => AnnouncementHome.Lamp($"lamp-{number}")).ToArray();
        output.WriteLine($"{devices} new: {(await StatementsAsync(sink, lamps)).Count} statements");
        output.WriteLine($"{devices} known, first time: {(await StatementsAsync(sink, lamps)).Count} statements");

        (await StatementsAsync(sink, lamps)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_device_among_unchanged_ones_is_stored_and_is_the_only_one_that_costs_statements()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        var lamps = Enumerable.Range(0, 20).Select(number => AnnouncementHome.Lamp($"lamp-{number}")).ToArray();
        await SettleAsync(sink, lamps);
        lamps[7] = AnnouncementHome.Lamp("lamp-7", "Moved lamp", dimmable: true);

        var alone = await StatementsAsync(sink, [lamps[7]]);
        output.WriteLine($"changed: {alone.Count} statements");
        alone.Should().NotBeEmpty();
        (await StatementsAsync(sink, [.. lamps.Where(lamp => lamp.SourceId != "lamp-7")])).Should().BeEmpty();

        var stored = await home.ReadAsync(db => db.LogicalDevices.AsNoTracking().Include(device => device.Sources)
            .SingleAsync(device => device.Sources.Any(source => source.ExternalId == "lamp-7")));
        stored.FriendlyName.Should().Be("Moved lamp");
        stored.Sources.Single().Capabilities.Select(capability => capability.CapabilityKey)
            .Should().BeEquivalentTo("light.isOn", "light.brightness");
    }

    [Fact]
    public async Task A_plugin_that_connects_again_costs_one_read_for_all_its_unchanged_devices()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var lamps = Enumerable.Range(0, 20).Select(number => AnnouncementHome.Lamp($"lamp-{number}")).ToArray();
        await SettleAsync(replica.Connect(home.Instance), lamps);
        var reconnected = replica.Connect(home.Instance);

        (await StatementsAsync(reconnected, lamps)).Should().ContainSingle().Which.Should().Contain("alerts");

        await reconnected.DeviceStateChangedAsync("topic/lamp-3", """{"state":"ON"}""", CancellationToken.None);
        await reconnected.WaitForSinkFlushAsync();
        (await home.ReadAsync(db => db.DeviceCurrentStates.AsNoTracking().Where(state => state.RawPayloadJson != null).CountAsync()))
            .Should().Be(1, "a report under the other name of the source still finds its device");
    }

    [Fact]
    public async Task Each_replica_checks_a_device_once_before_it_skips_announcements()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var lamps = Enumerable.Range(0, 20).Select(number => AnnouncementHome.Lamp($"lamp-{number}")).ToArray();
        await SettleAsync((await home.StartReplicaAsync()).Connect(home.Instance), lamps);
        var sink = (await home.StartReplicaAsync()).Connect(home.Instance);

        var first = await StatementsAsync(sink, lamps);
        output.WriteLine($"{lamps.Length} known after a start: {first.Count} statements");
        first.Should().HaveCountGreaterThan(lamps.Length);
        (await StatementsAsync(sink, lamps)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ChangesOnEitherReplica))]
    public async Task An_announcement_is_checked_against_the_database_after(string change, bool onAnotherReplica)
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var setting = await Setting.CreateAsync(home);
        var acting = onAnotherReplica ? await home.StartReplicaAsync() : setting.Replica;

        await Changes[change](setting, acting);
        if (onAnotherReplica)
        {
            await setting.Replica.HearAsync(acting);
        }

        (await StatementsAsync(setting.Sink, [setting.Lamp])).Should().NotBeEmpty();
        await SettleAsync(setting.Sink, [setting.Lamp]);
        (await StatementsAsync(setting.Sink, [setting.Lamp])).Should().BeEmpty();
        (await home.ReadAsync(db => db.LogicalDevices.AsNoTracking()
                .SelectMany(device => device.Sources).SingleAsync(source => source.ExternalId == Own))).Health
            .Should().Be(SourceHealth.Online);
    }

    [Fact]
    public async Task An_announcement_is_checked_after_the_replica_lost_and_regained_the_bus()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var setting = await Setting.CreateAsync(home);

        await setting.Replica.Bus.TriggerReconcileAsync(ClusterChannels.DeviceIngestViewChanged);

        (await StatementsAsync(setting.Sink, [setting.Lamp])).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_change_stored_while_an_announcement_is_being_checked_makes_the_next_one_checked_too()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        var lamp = AnnouncementHome.Lamp(Own);
        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);
        replica.Correlation.Next = () => replica.ChangeAsync(async db =>
        {
            var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync();
            device.RecordSourceHealth(device.Sources.Single().Id, SourceHealth.Offline, home.Clock.UtcNow);
        });
        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);

        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);

        (await home.ReadAsync(db => db.LogicalDevices.AsNoTracking().Include(device => device.Sources).SingleAsync()))
            .Sources.Single().Health.Should().Be(SourceHealth.Online);
    }

    [Fact]
    public async Task An_announcement_whose_onboarding_check_failed_is_repeated_in_full()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var replica = await home.StartReplicaAsync();
        var sink = replica.Connect(home.Instance);
        var lamp = AnnouncementHome.Lamp(Own);
        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);
        replica.Correlation.Next = () => throw new InvalidOperationException("The database did not answer.");
        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);

        var asked = false;
        replica.Correlation.Next = () =>
        {
            asked = true;
            return Task.CompletedTask;
        };
        await sink.DeviceDiscoveredAsync(lamp, CancellationToken.None);

        asked.Should().BeTrue();
    }

    [Fact]
    public async Task An_announcement_that_names_replaced_sources_is_always_checked()
    {
        await using var home = await AnnouncementHome.CreateAsync();
        var sink = (await home.StartReplicaAsync()).Connect(home.Instance);
        var strip = new DiscoveredOutletDevice("strip", "Strip", null, Channels: [new DiscoveredSwitchChannel(0, "Left", "state_l1", true)])
        {
            Replacements = [new SourceChannelReplacement("plug", null, "strip", 0)],
        };
        await SettleAsync(sink, [strip]);

        (await StatementsAsync(sink, [strip])).Should().NotBeEmpty();
    }

    private static async Task SettleAsync(InfrastructureDeviceEventSink sink, IReadOnlyList<TypedDiscoveredDevice> devices)
    {
        for (var round = 0; round < 2; round++)
        {
            foreach (var device in devices)
            {
                await sink.DeviceDiscoveredAsync(device, CancellationToken.None);
            }
        }
    }

    private static Task<IReadOnlyList<string>> StatementsAsync(InfrastructureDeviceEventSink sink, IReadOnlyList<TypedDiscoveredDevice> devices) =>
        RoundTripCounter.MeasureAsync(async () =>
        {
            foreach (var device in devices)
            {
                await sink.DeviceDiscoveredAsync(device, CancellationToken.None);
            }
        });

    private sealed class Setting
    {
        public required AnnouncementHome Home { get; init; }

        public required AnnouncementReplica Replica { get; init; }

        public required InfrastructureDeviceEventSink Sink { get; init; }

        public DiscoveredLightDevice Lamp { get; } = AnnouncementHome.Lamp(Own);

        public Guid Device { get; private set; }

        public Guid OwnSource { get; private set; }

        public Guid PeerSource { get; private set; }

        public Guid SpareDevice { get; private set; }

        public DateTimeOffset Now => Home.Clock.UtcNow;

        public static async Task<Setting> CreateAsync(AnnouncementHome home)
        {
            var replica = await home.StartReplicaAsync();
            var setting = new Setting { Home = home, Replica = replica, Sink = replica.Connect(home.Instance) };
            var peer = replica.Connect(home.PeerInstance);
            await setting.Sink.DeviceDiscoveredAsync(setting.Lamp, CancellationToken.None);
            await setting.Sink.DeviceDiscoveredAsync(AnnouncementHome.Lamp(Spare), CancellationToken.None);
            await peer.DeviceDiscoveredAsync(AnnouncementHome.Lamp(Peer), CancellationToken.None);
            var (own, spare, absorbed) = (await setting.OwnerAsync(Own), await setting.OwnerAsync(Spare), await setting.OwnerAsync(Peer));
            await replica.ManageAsync(service => service.MergeAsync(own.Id, absorbed.Id));
            await replica.ManageAsync(service => service.RenameAsync(own.Id, "Named by the user"));
            setting.Device = own.Id;
            setting.SpareDevice = spare.Id;
            setting.OwnSource = own.Sources.Single().Id;
            setting.PeerSource = absorbed.Sources.Single().Id;
            await SettleAsync(setting.Sink, [setting.Lamp]);
            (await StatementsAsync(setting.Sink, [setting.Lamp])).Should().BeEmpty();
            replica.Bus.Published.Clear();
            return setting;
        }

        public Task<LogicalDevice> DeviceAsync(ReeveDbContext db) =>
            db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == Device);

        private Task<LogicalDevice> OwnerAsync(string externalId) =>
            Home.ReadAsync(db => db.LogicalDevices.AsNoTracking().Include(device => device.Sources)
                .SingleAsync(device => device.Sources.Any(source => source.ExternalId == externalId)));
    }
}
