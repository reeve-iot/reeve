using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class RetiredDevicePurgerTests
{
    [Fact]
    public async Task Purges_an_old_unreferenced_retired_device_through_removal_rows()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Purges_an_old_unreferenced_retired_device_through_removal_rows)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        var purger = CreatePurger(db, []);

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);
        (await db.LogicalDevices.AnyAsync(device => device.Id == retired.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_purged_device_has_its_alert_synced_so_it_clears()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_purged_device_has_its_alert_synced_so_it_clears)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        var alerts = Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>();

        (await CreatePurger(db, [], alerts: alerts).PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);

        await alerts.Received(1).SyncDevicesAsync(Arg.Is<IEnumerable<Guid>>(ids => ids.Single() == retired.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Keeps_a_retired_device_when_a_saved_reference_remains()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Keeps_a_retired_device_when_a_saved_reference_remains)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        var referenceSource = Substitute.For<IDeviceReferenceSource>();
        referenceSource.ObjectType.Returns("scene");
        referenceSource.ReadForDeviceAsync(retired.Id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DeviceReference>>(
            [new DeviceReference("scene", Guid.NewGuid(), "action:one", retired.Id, "light.isOn", null, null, DeviceReferenceKind.Write)]));
        var purger = CreatePurger(db, [referenceSource]);

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(0);
        (await db.LogicalDevices.AnyAsync(device => device.Id == retired.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Channel_labels_on_the_retired_device_do_not_keep_it()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Channel_labels_on_the_retired_device_do_not_keep_it)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), retired.Id, "light.channels", 1, "Left"));
        await db.SaveChangesAsync();
        var purger = CreatePurger(db, [new ChannelLabelReferenceSource(db)]);

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);
    }

    [Fact]
    public async Task A_helper_a_collapse_left_on_the_retired_device_goes_with_it_and_the_purge_warns()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_helper_a_collapse_left_on_the_retired_device_goes_with_it_and_the_purge_warns)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        var user = Guid.NewGuid();
        db.SeedUser(user);
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, "left_behind", "Left behind", "false", "{}", retired.Id, user, now);
        db.Helpers.Add(helper);
        await db.SaveChangesAsync();
        var logger = new WarningCounter();

        (await CreatePurger(db, [], logger).PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);

        logger.Warnings.Should().Be(1);
        (await db.Helpers.AsNoTracking().AnyAsync(item => item.Id == helper.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_a_retired_device_that_is_a_utility_meter_source()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Keeps_a_retired_device_that_is_a_utility_meter_source)}-{Guid.NewGuid():N}");
        var retired = await SeedRetiredDeviceAsync(db, now.AddDays(-40));
        db.UtilityMeters.Add(UtilityMeterFor(retired.Id));
        await db.SaveChangesAsync();

        var logger = new WarningCounter();

        (await CreatePurger(db, [], logger).PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(0);
        (await db.LogicalDevices.AnyAsync(device => device.Id == retired.Id)).Should().BeTrue();
        logger.Warnings.Should().Be(0, "a metered device is passed over, not attempted and refused on every tick");
    }

    [Fact]
    public async Task A_candidate_whose_purge_fails_does_not_stop_the_ones_behind_it()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_candidate_whose_purge_fails_does_not_stop_the_ones_behind_it)}-{Guid.NewGuid():N}");
        var failing = AddRetiredDevice(db, now.AddDays(-60));
        var healthy = AddRetiredDevice(db, now.AddDays(-40));
        await db.SaveChangesAsync();
        var referenceSource = Substitute.For<IDeviceReferenceSource>();
        referenceSource.ObjectType.Returns("scene");
        referenceSource.ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            (Guid)call[0] == failing.Id
                ? Task.FromException<IReadOnlyList<DeviceReference>>(new InvalidOperationException("reference store unavailable"))
                : Task.FromResult<IReadOnlyList<DeviceReference>>([]));
        var logger = new WarningCounter();

        (await CreatePurger(db, [referenceSource], logger).PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);

        (await db.LogicalDevices.AnyAsync(device => device.Id == healthy.Id)).Should().BeFalse();
        (await db.LogicalDevices.AnyAsync(device => device.Id == failing.Id)).Should().BeTrue();
        logger.Warnings.Should().Be(1);
    }

    [Fact]
    public async Task Referenced_old_devices_do_not_starve_the_ones_behind_them()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Referenced_old_devices_do_not_starve_the_ones_behind_them)}-{Guid.NewGuid():N}");
        var referenced = new HashSet<Guid>();
        for (var i = 0; i < 101; i++) referenced.Add(AddRetiredDevice(db, now.AddDays(-60 - i)).Id);
        var free = AddRetiredDevice(db, now.AddDays(-35));
        await db.SaveChangesAsync();
        var referenceSource = Substitute.For<IDeviceReferenceSource>();
        referenceSource.ObjectType.Returns("scene");
        referenceSource.ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(referenced.Contains((Guid)call[0])
                ? [new DeviceReference("scene", Guid.NewGuid(), "action:one", (Guid)call[0], "light.isOn", null, null, DeviceReferenceKind.Write)]
                : []));

        (await CreatePurger(db, [referenceSource]).PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);
        (await db.LogicalDevices.AnyAsync(device => device.Id == free.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_tick_examines_a_bounded_window_and_the_cursor_reaches_the_devices_behind_it()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_tick_examines_a_bounded_window_and_the_cursor_reaches_the_devices_behind_it)}-{Guid.NewGuid():N}");
        var referenced = new HashSet<Guid>();
        for (var i = 0; i < 5; i++) referenced.Add(AddRetiredDevice(db, now.AddDays(-60 - i)).Id);
        var free = AddRetiredDevice(db, now.AddDays(-35));
        await db.SaveChangesAsync();
        var examined = new List<Guid>();
        var referenceSource = Substitute.For<IDeviceReferenceSource>();
        referenceSource.ObjectType.Returns("scene");
        referenceSource.ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            examined.Add((Guid)call[0]);
            return Task.FromResult<IReadOnlyList<DeviceReference>>(referenced.Contains((Guid)call[0])
                ? [new DeviceReference("scene", Guid.NewGuid(), "action:one", (Guid)call[0], "light.isOn", null, null, DeviceReferenceKind.Write)]
                : []);
        });
        var purger = CreatePurger(db, [referenceSource]);
        var cursor = new RetiredDevicePurgeCursor();

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None, maxExamined: 2, cursor: cursor)).Should().Be(0);
        examined.Should().HaveCount(2);
        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None, maxExamined: 2, cursor: cursor)).Should().Be(0);
        examined.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None, maxExamined: 2, cursor: cursor)).Should().Be(1);

        (await db.LogicalDevices.AnyAsync(device => device.Id == free.Id)).Should().BeFalse();
        (await db.LogicalDevices.CountAsync(device => referenced.Contains(device.Id))).Should().Be(5);
    }

    [Fact]
    public async Task The_cursor_wraps_to_the_start_once_the_window_runs_past_the_last_candidate()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_cursor_wraps_to_the_start_once_the_window_runs_past_the_last_candidate)}-{Guid.NewGuid():N}");
        var first = AddRetiredDevice(db, now.AddDays(-60));
        AddRetiredDevice(db, now.AddDays(-50));
        await db.SaveChangesAsync();
        var releaseFirst = false;
        var referenceSource = Substitute.For<IDeviceReferenceSource>();
        referenceSource.ObjectType.Returns("scene");
        referenceSource.ReadForDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            Task.FromResult<IReadOnlyList<DeviceReference>>(!releaseFirst || (Guid)call[0] != first.Id
                ? [new DeviceReference("scene", Guid.NewGuid(), "action:one", (Guid)call[0], "light.isOn", null, null, DeviceReferenceKind.Write)]
                : []));
        var purger = CreatePurger(db, [referenceSource]);
        var cursor = new RetiredDevicePurgeCursor();

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None, maxExamined: 5, cursor: cursor)).Should().Be(0);
        releaseFirst = true;
        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None, maxExamined: 5, cursor: cursor)).Should().Be(1);
        (await db.LogicalDevices.AnyAsync(device => device.Id == first.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Skips_a_device_a_source_returned_to_after_it_was_listed()
    {
        var now = DateTimeOffset.UtcNow;
        var name = $"{nameof(Skips_a_device_a_source_returned_to_after_it_was_listed)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, "returning", "Switch", null, now.AddDays(-50));
        var current = new LogicalDevice(Guid.NewGuid(), "Switch", "Now", null, source, now.AddDays(-50));
        LogicalDevice retired;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            retired = AddRetiredDevice(seed, now.AddDays(-40));
            seed.LogicalDevices.Add(current);
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, now.AddDays(-50), now.AddDays(-50),
                capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(
                    new CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Switch, [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, true, "s")]),
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
            await seed.LogicalDevices.Where(device => device.Id == retired.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(device => device.RehomedSourceId, source.Id));
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        var signal = new DeviceModelJobSignal();
        var real = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var gate = Substitute.For<IDeviceModelGate>();
        gate.LockForModelChangeAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
                {
                    var otherSignal = new DeviceModelJobSignal();
                    await GateTestKit.Gate(other, new EfDeviceModelJobStore(other, otherSignal, TimeProvider.System), otherSignal).ApplyAsync(source.Id,
                        ModelChangeOrigin.Discovery,
                        new CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Light, [new CapabilityAvailability("light.state", CapabilityKind.Toggle, true, "l")]),
                        CancellationToken.None);
                }
                await real.LockForModelChangeAsync((IReadOnlyCollection<Guid>)call[0], (IReadOnlyCollection<Guid>)call[1], (CancellationToken)call[2]);
            });
        var purger = new RetiredDevicePurger(db, gate, [], Substitute.For<ILogicalDeviceRealtimeNotifier>(),
            Substitute.For<IDeviceHistorySweepSignal>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NullLogger<RetiredDevicePurger>.Instance);

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(0);
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == retired.Id)).RetiredAtUtc.Should().BeNull();
        (await verify.DeviceSources.CountAsync(row => EF.Property<Guid>(row, "LogicalDeviceId") == retired.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Keeps_a_retired_camera_that_a_baby_monitor_profile_names_and_purges_it_once_the_profile_is_gone()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Keeps_a_retired_camera_that_a_baby_monitor_profile_names_and_purges_it_once_the_profile_is_gone)}-{Guid.NewGuid():N}");
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var camera = AddRetiredDevice(db, now.AddDays(-40), "Camera");
        var profile = new BabyMonitorProfile(Guid.NewGuid(), creatorId, now.AddDays(-50));
        profile.Configure(new BabyMonitorProfileSettings("Nursery", camera.Id, ["cry"], BabyMonitorSoundSensitivity.Medium,
            null, false, 30, 5, null), now.AddDays(-50));
        db.BabyMonitorProfiles.Add(profile);
        await db.SaveChangesAsync();
        var purger = CreatePurger(db, ProductionReferenceSources(db));

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(0);

        (await db.LogicalDevices.AnyAsync(device => device.Id == camera.Id)).Should().BeTrue();
        (await db.BabyMonitorProfiles.AsNoTracking().SingleAsync(item => item.Id == profile.Id)).CameraDeviceId.Should().Be(camera.Id);

        db.BabyMonitorProfiles.Remove(profile);
        await db.SaveChangesAsync();

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);
        (await db.LogicalDevices.AnyAsync(device => device.Id == camera.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_a_retired_camera_while_any_of_two_baby_monitor_profiles_still_names_it()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Keeps_a_retired_camera_while_any_of_two_baby_monitor_profiles_still_names_it)}-{Guid.NewGuid():N}");
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var camera = AddRetiredDevice(db, now.AddDays(-40), "Camera");
        var first = new BabyMonitorProfile(Guid.NewGuid(), creatorId, now.AddDays(-50));
        first.Configure(new BabyMonitorProfileSettings("Nursery", camera.Id, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now.AddDays(-50));
        var second = new BabyMonitorProfile(Guid.NewGuid(), creatorId, now.AddDays(-50));
        second.Configure(new BabyMonitorProfileSettings("Guest room", camera.Id, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now.AddDays(-50));
        db.BabyMonitorProfiles.AddRange(first, second);
        await db.SaveChangesAsync();
        var purger = CreatePurger(db, ProductionReferenceSources(db));

        db.BabyMonitorProfiles.Remove(first);
        await db.SaveChangesAsync();
        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(0);
        (await db.LogicalDevices.AnyAsync(device => device.Id == camera.Id)).Should().BeTrue();

        db.BabyMonitorProfiles.Remove(second);
        await db.SaveChangesAsync();
        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);
    }

    private static IDeviceReferenceSource[] ProductionReferenceSources(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        using var provider = services.BuildServiceProvider();
        return typeof(RetiredDevicePurger).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsInterface: false } && typeof(IDeviceReferenceSource).IsAssignableFrom(type))
            .Where(type => type.GetConstructors().Single().GetParameters().All(parameter => parameter.ParameterType == typeof(ReeveDbContext)))
            .Select(type => (IDeviceReferenceSource)ActivatorUtilities.CreateInstance(provider, type))
            .ToArray();
    }

    private static UtilityMeter UtilityMeterFor(Guid deviceId) => new(Guid.NewGuid(), "Main power", UtilityType.Electricity,
        deviceId, "power", "W", MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow);

    private static RetiredDevicePurger CreatePurger(ReeveDbContext db, IEnumerable<IDeviceReferenceSource> sources,
        ILogger<RetiredDevicePurger>? logger = null, Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts? alerts = null)
    {
        var signal = new DeviceModelJobSignal();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        return new RetiredDevicePurger(db, gate, sources,
            Substitute.For<ILogicalDeviceRealtimeNotifier>(), Substitute.For<IDeviceHistorySweepSignal>(),
            alerts ?? NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), logger ?? NullLogger<RetiredDevicePurger>.Instance);
    }

    private sealed class WarningCounter : ILogger<RetiredDevicePurger>
    {
        public int Warnings { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings++;
        }
    }

    private static async Task<LogicalDevice> SeedRetiredDeviceAsync(ReeveDbContext db, DateTimeOffset retiredAtUtc)
    {
        var device = AddRetiredDevice(db, retiredAtUtc);
        await db.SaveChangesAsync();
        return device;
    }

    private static LogicalDevice AddRetiredDevice(ReeveDbContext db, DateTimeOffset retiredAtUtc, string type = "Light")
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, Guid.NewGuid().ToString("N"), type, "test", retiredAtUtc.AddDays(-1));
        var original = new LogicalDevice(Guid.NewGuid(), type, "Old light", null, source, retiredAtUtc.AddDays(-1));
        var result = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), retiredAtUtc);
        db.LogicalDevices.AddRange(result.From, result.Target);
        return result.From;
    }
}
