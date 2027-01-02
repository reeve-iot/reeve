using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;
using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceOutageTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 31, 9, 0, 0, TimeSpan.Zero));
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Guid _peerInstance = Guid.NewGuid();
    private readonly Guid _alone = Guid.NewGuid();
    private readonly Guid _shared = Guid.NewGuid();
    private readonly Guid _reportedOffline = Guid.NewGuid();

    [Fact]
    public async Task Disabling_an_instance_records_its_sources_offline_and_fails_a_shared_device_over()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var peerSource = await SourceOfAsync(db, _shared, _peerInstance);
        db.PluginInstances.Single(i => i.Id == _instance).SetEnabled(false, _clock.UtcNow);
        await db.SaveChangesAsync();

        await WithOutageAsync(provider, outage => outage.RecordIfDisabledAsync(_instance, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline);
        var shared = await LoadAsync(db, _shared);
        shared.Availability.Should().Be(DeviceAvailability.Online, "the peer instance still reaches the device");
        shared.ActiveSourceId.Should().Be(peerSource);
    }

    [Fact]
    public async Task An_outage_push_is_stamped_with_the_device_row_so_a_lagging_clock_cannot_stamp_it_older_than_the_last_change()
    {
        await using var db = await SeedAsync();
        var lastChange = _clock.UtcNow.AddMinutes(10);
        await db.LogicalDevices.Where(d => d.Id == _alone)
            .ExecuteUpdateAsync(d => d.SetProperty(p => p.UpdatedAtUtc, lastChange));
        var availability = Substitute.For<IDeviceRealtimeNotifier>();
        var pushed = new List<DeviceAvailabilityChangedEvent>();
        availability.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = CreateProvider(db, availability: availability);

        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));

        pushed.Should().ContainSingle(e => e.DeviceId == _alone).Which.UpdatedAtUtc.Should().Be(lastChange,
            "the device last changed after this replica's clock reading, so its push must not look older than that change");
        pushed.Should().ContainSingle(e => e.DeviceId == _shared).Which.UpdatedAtUtc.Should().Be(_clock.UtcNow,
            "a device last changed before the outage is stamped with the outage itself");
    }

    [Fact]
    public async Task Losing_and_regaining_a_source_names_the_device_only_where_the_active_source_switches()
    {
        await using var db = await SeedAsync();
        var announced = new AnnouncedChanges();
        await using var provider = CreateProvider(db, follower: announced);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);

        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));

        announced.Take().Should().Contain(
        [
            new Change(ChangeKind.DeviceSource, aloneSource),
            new Change(ChangeKind.DeviceHealth, _alone),
            new Change(ChangeKind.DeviceHealth, _shared),
            new Change(ChangeKind.Device, _shared),
        ]).And.NotContain(new Change(ChangeKind.Device, _alone));

        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None));

        announced.Take().Should().Contain([new Change(ChangeKind.DeviceHealth, _shared), new Change(ChangeKind.Device, _shared)])
            .And.NotContain(new Change(ChangeKind.Device, _alone));

        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Offline);

        announced.Take().Should().Contain(new Change(ChangeKind.DeviceHealth, _alone))
            .And.NotContain(change => change.Kind == ChangeKind.Device);
    }

    [Fact]
    public async Task Stopping_an_enabled_instance_for_a_restart_records_nothing()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);

        await WithOutageAsync(provider, outage => outage.RecordIfDisabledAsync(_instance, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
    }

    [Fact]
    public async Task The_next_start_lifts_the_outage_and_keeps_what_the_driver_reported()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var ownSource = await SourceOfAsync(db, _shared, _instance);

        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
        (await LoadAsync(db, _shared)).ActiveSourceId.Should().Be(ownSource);
        (await LoadAsync(db, _reportedOffline)).Availability.Should().Be(DeviceAvailability.Offline,
            "the driver reported that device Offline before the outage, and nothing has said otherwise since");
    }

    [Fact]
    public async Task The_values_a_lift_pushes_for_a_single_source_device_are_not_later_than_its_availability()
    {
        await using var db = await SeedAsync();
        var client = Substitute.For<IDeviceRealtimeNotifier>();
        var values = new System.Collections.Concurrent.ConcurrentQueue<DeviceStateChangedEvent>();
        var availability = new System.Collections.Concurrent.ConcurrentQueue<DeviceAvailabilityChangedEvent>();
        client.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(values.Enqueue), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
                return Task.CompletedTask;
            });
        client.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(availability.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = CreateProvider(db, availability: client, announcingSwitches: true);
        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        values.Clear();
        availability.Clear();
        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None));

        var pushed = values.Should().ContainSingle(e => e.DeviceId == _alone).Subject;
        var followed = availability.Should().ContainSingle(e => e.DeviceId == _alone).Subject;
        followed.Availability.Should().Be(nameof(DeviceAvailability.Online));
        pushed.CapturedAtUtc.Should().BeOnOrBefore(followed.UpdatedAtUtc);
    }

    [Fact]
    public async Task A_driver_report_during_the_outage_outranks_the_lift()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);

        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(5);
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>()
                .RecordSourceHealthAsync(_alone, aloneSource, ContractSourceHealth.Offline, _clock.UtcNow);
        }
        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline);
    }

    [Fact]
    public async Task A_driver_reassert_during_the_outage_outranks_the_lift()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);

        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(5);
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>()
                .RecordSourceHealthAsync(_alone, aloneSource, ContractSourceHealth.Offline, _clock.UtcNow);
        }
        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline);
    }

    [Fact]
    public async Task A_driver_report_loaded_before_a_lift_commits_keeps_its_offline()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(5);

        var liftBeforeSave = new RunOnceBeforeSave(() => WithOutageAsync(provider, outage => outage.LiftAsync(_instance, CancellationToken.None)));
        await using (var driverDb = new ReeveDbContext(TestContextOptions.Plain(db.Database.GetConnectionString())
            .AddInterceptors(liftBeforeSave)
            .Options))
        {
            var driver = new PluginDeviceRuntimeService(
                driverDb,
                NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), _clock, new NoOpDeviceRealtimeNotifier(), NullLogger<PluginDeviceRuntimeService>.Instance,
                provider.GetRequiredService<DeviceIngestViewCache>(), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>());
            await driver.RecordSourceHealthAsync(_alone, aloneSource, ContractSourceHealth.Offline, _clock.UtcNow);
        }

        liftBeforeSave.Ran.Should().BeTrue();
        db.ChangeTracker.Clear();
        var alone = await LoadAsync(db, _alone);
        alone.Availability.Should().Be(DeviceAvailability.Offline);
        alone.Sources.Single().OfflineByHost.Should().BeFalse();
    }

    [Fact]
    public async Task WrittenDuringAbsenceBeforeRead_Marked()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Online);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(4);

        var marked = await RecordSessionAbsentAsync(provider, _clock.UtcNow);

        marked.Should().Contain(aloneSource, "a stray Online before the read is not a report from the session");
        marked.Should().NotContain(await SourceOfAsync(db, _reportedOffline, _instance), "the driver had it Offline already");
        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline);
        (await LoadAsync(db, _alone)).Sources.Single().OfflineByHost.Should().BeTrue();
    }

    [Fact]
    public async Task ReportedAfterRead_NotMarked()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        var readAt = _clock.UtcNow.AddMinutes(5);
        _clock.UtcNow = readAt.AddSeconds(1);
        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Online);

        var marked = await RecordSessionAbsentAsync(provider, readAt);

        marked.Should().NotContain(aloneSource, "a session reported it after the read");
        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
        (await LoadAsync(db, _shared)).Sources.Single(s => s.PluginInstanceId == _instance).OfflineByHost
            .Should().BeTrue("a source nothing reported on is marked in the same call");
    }

    [Fact]
    public async Task ReportedAtTheReadInstant_NotMarked()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        var readAt = _clock.UtcNow.AddMinutes(5);
        _clock.UtcNow = readAt;
        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Online);

        var marked = await RecordSessionAbsentAsync(provider, readAt);

        marked.Should().NotContain(aloneSource, "a report stamped at the read instant was not before it");
        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
    }

    [Fact]
    public async Task AReportThatLandsBetweenTheSelectAndTheUpdate_IsNotReportedAsMarked()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        var sharedOwn = await SourceOfAsync(db, _shared, _instance);
        var readAt = _clock.UtcNow.AddMinutes(5);
        _clock.UtcNow = readAt.AddSeconds(1);
        var reportInTheGap = new BeforeFirstUpdate(() => ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Online));
        await using var outageProvider = CreateProvider(db, reportInTheGap);

        var marked = await RecordSessionAbsentAsync(outageProvider, readAt);

        reportInTheGap.Ran.Should().BeTrue();
        marked.Should().Equal([sharedOwn], "the report won the row, so only the source the update really changed is claimed");
        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
    }

    [Fact]
    public async Task LiftSeenSince_LiftsOnlyWhatTheCurrentSessionReported()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        var connectedAt = _clock.UtcNow.AddMinutes(1);
        _clock.UtcNow = connectedAt;
        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Online);
        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));

        await WithOutageAsync(provider, outage => outage.LiftSeenSinceAsync(_instance, connectedAt, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online, "it was reported at the instant the session connected");
        var sharedOwn = (await LoadAsync(db, _shared)).Sources.Single(s => s.PluginInstanceId == _instance);
        sharedOwn.Health.Should().Be(SourceHealth.Offline, "nothing reported it since the session connected");
        sharedOwn.OfflineByHost.Should().BeTrue();
    }

    [Fact]
    public async Task LiftSeenSince_NothingReportedInTheSession_LiftsNothing()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        await WithOutageAsync(provider, outage => outage.RecordAsync(_instance, CancellationToken.None));

        await WithOutageAsync(provider, outage =>
            outage.LiftSeenSinceAsync(_instance, _clock.UtcNow.AddMinutes(1), CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline, "no report of the session cleared its mark");
    }

    [Fact]
    public async Task OtherInstanceUntouched()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);

        await RecordSessionAbsentAsync(provider, _clock.UtcNow.AddMinutes(5));

        db.ChangeTracker.Clear();
        var shared = await LoadAsync(db, _shared);
        var peer = shared.Sources.Single(s => s.PluginInstanceId == _peerInstance);
        peer.Health.Should().Be(SourceHealth.Online);
        peer.OfflineByHost.Should().BeFalse();
        shared.Availability.Should().Be(DeviceAvailability.Online);
    }

    [Fact]
    public async Task LiftIds_LeavesDisableMarkAlone()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var marked = await RecordSessionAbsentAsync(provider, _clock.UtcNow.AddMinutes(5));
        var late = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, late, "late", "Fan", "Switch", null, DeviceAvailability.Online, _clock.UtcNow.AddMinutes(10), _instance);
        db.PluginInstances.Single(i => i.Id == _instance).SetEnabled(false, _clock.UtcNow);
        await db.SaveChangesAsync();
        await WithOutageAsync(provider, outage => outage.RecordIfDisabledAsync(_instance, CancellationToken.None));

        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, marked, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Online);
        var disabled = await LoadAsync(db, late);
        disabled.Availability.Should().Be(DeviceAvailability.Offline, "the disable's mark is not the session pass's to lift");
        disabled.Sources.Single().OfflineByHost.Should().BeTrue();
    }

    [Fact]
    public async Task LiftIds_LeavesADriverReportedOfflineAlone()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        var aloneSource = await SourceOfAsync(db, _alone, _instance);
        var marked = await RecordSessionAbsentAsync(provider, _clock.UtcNow.AddMinutes(5));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(6);
        await ReportAsync(provider, _alone, aloneSource, ContractSourceHealth.Offline);

        await WithOutageAsync(provider, outage => outage.LiftAsync(_instance, marked, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await LoadAsync(db, _alone)).Availability.Should().Be(DeviceAvailability.Offline);
        (await LoadAsync(db, _shared)).Sources.Single(s => s.PluginInstanceId == _instance).Health
            .Should().Be(SourceHealth.Online, "the other marked source is lifted");
    }

    [Fact]
    public async Task DiscoveryAfterMark_Online()
    {
        await using var db = await SeedAsync();
        await using var provider = CreateProvider(db);
        await RecordSessionAbsentAsync(provider, _clock.UtcNow.AddMinutes(5));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(6);

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>().SyncDiscoveredDeviceAsync(
                new PluginDeviceRuntimeDiscoveryRequest(_instance, "alone", "alone", "Switch", "Lamp", null),
                Array.Empty<Reeve.Contracts.Devices.DeviceCapabilityDto>(), ContractSourceHealth.Online);
        }

        db.ChangeTracker.Clear();
        var alone = await LoadAsync(db, _alone);
        alone.Availability.Should().Be(DeviceAvailability.Online);
        alone.Sources.Single().OfflineByHost.Should().BeFalse();
    }

    private async Task<IReadOnlyList<Guid>> RecordSessionAbsentAsync(ServiceProvider provider, DateTimeOffset readAtUtc)
    {
        IReadOnlyList<Guid> marked = [];
        await WithOutageAsync(provider, async outage => marked = await outage.RecordSessionAbsentAsync(_instance, readAtUtc, CancellationToken.None));
        return marked;
    }

    private async Task ReportAsync(ServiceProvider provider, Guid deviceId, Guid sourceId, ContractSourceHealth health)
    {
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>()
            .RecordSourceHealthAsync(deviceId, sourceId, health, _clock.UtcNow);
    }

    private async Task<ReeveDbContext> SeedAsync()
    {
        var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(_instance);
        db.SeedPluginInstance(_peerInstance, "peer-plugin");
        var now = _clock.UtcNow;
        LogicalDeviceTestBuilder.AddLogicalDevice(db, _alone, "alone", "Lamp", "Switch", null, DeviceAvailability.Online, now, _instance);
        var shared = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, _shared, "shared", "Plug", "Switch", null, DeviceAvailability.Online, now, _instance);
        shared.AttachSource(new DeviceSource(_peerInstance, "shared-peer", "Switch", null, now), now);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, _reportedOffline, "unplugged", "Fan", "Switch", null, DeviceAvailability.Offline, now, _instance);
        await db.SaveChangesAsync();
        return db;
    }

    private ServiceProvider CreateProvider(
        ReeveDbContext dbContext, DbCommandInterceptor? interceptor = null, IDeviceRealtimeNotifier? availability = null,
        bool announcingSwitches = false, IReplicaChangeFollower? follower = null)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        if (follower is not null)
            services.AddSingleton(follower);
        services.AddScoped(sp =>
        {
            var options = TestContextOptions.Watched(connectionString, sp);
            if (interceptor is not null)
                options.AddInterceptors(interceptor);
            return new ReeveDbContext(options.Options);
        });
        services.AddSingleton<ISystemClock>(_clock);
        services.AddSingleton(availability ?? new NoOpDeviceRealtimeNotifier());
        services.AddSingleton(Options.Create(new AutomationFreshnessOptions()));
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton<IActiveSourceSwitches, RecordingSourceSwitches>();
        services.AddScoped<IPluginInstanceOutage, PluginInstanceOutage>();
        if (announcingSwitches)
            services.AddActiveSourceSwitches();
        return services.BuildServiceProvider();
    }

    private static async Task WithOutageAsync(ServiceProvider provider, Func<IPluginInstanceOutage, Task> act)
    {
        using var scope = provider.CreateScope();
        await act(scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>());
    }

    private static Task<LogicalDevice> LoadAsync(ReeveDbContext db, Guid deviceId) =>
        db.LogicalDevices.AsNoTracking().Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);

    private static async Task<Guid> SourceOfAsync(ReeveDbContext db, Guid deviceId, Guid instanceId) =>
        (await LoadAsync(db, deviceId)).Sources.Single(s => s.PluginInstanceId == instanceId).Id;

    private sealed class AnnouncedChanges : IReplicaChangeFollower
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Change> seen = new();

        public IReadOnlySet<ChangeKind> Kinds { get; } = Enum.GetValues<ChangeKind>().ToHashSet();

        public Change[] Take()
        {
            var taken = seen.ToArray();
            seen.Clear();
            return taken;
        }

        public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
        {
            foreach (var change in changes)
            {
                seen.Enqueue(change);
            }

            return Task.CompletedTask;
        }

        public Task ReconcileAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class BeforeFirstUpdate(Func<Task> action) : DbCommandInterceptor
    {
        private int _ran;

        public bool Ran => _ran == 1;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.Ordinal) && Interlocked.Exchange(ref _ran, 1) == 0)
                await action();
            return result;
        }
    }

    private sealed class RunOnceBeforeSave(Func<Task> action) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await action();
            }

            return result;
        }
    }
}
