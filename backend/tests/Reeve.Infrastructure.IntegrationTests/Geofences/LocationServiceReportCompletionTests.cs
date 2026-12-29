using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

[Collection("InfrastructureIntegration")]
public sealed class LocationServiceReportCompletionTests
{
    private const double HomeLat = 52.0;
    private const double HomeLon = 21.0;
    private const double AwayLat = 53.0;

    private readonly string dbKey = Guid.NewGuid().ToString();
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private readonly ReeveDbContext seed;
    private readonly GeofenceFireRig fires;
    private readonly IDeviceRealtimeNotifier notifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly List<DeviceStateSnapshot> published = [];
    private readonly Guid geofenceId = Guid.NewGuid();
    private readonly CancelAfterSave cancelAfterSave = new();

    public LocationServiceReportCompletionTests()
    {
        seed = TestDbContextFactory.Create(dbKey);
        seed.SeedUser(userId);
        seed.SeedHome(SeedIds.HomeId);
        seed.Homes.Single(home => home.Id == SeedIds.HomeId).UpdateLocation(HomeLat, HomeLon, 100);
        seed.Geofences.Add(new Geofence(geofenceId, "Home", HomeLat, HomeLon, 200, userId));
        seed.SaveChanges();
        fires = new GeofenceFireRig(userId);
        fires.Watch(geofenceId);
    }

    private LocationService Service(params IInterceptor[] interceptors)
    {
        var context = TestDbContextFactory.Create(dbKey, ensureFresh: false, ensureCreated: false, interceptors: interceptors);
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        feed.Subscribe((snapshot, _) =>
        {
            published.Add(snapshot);
            return Task.CompletedTask;
        });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        return new LocationService(
            context,
            notifier,
            feed,
            fires,
            fires,
            clock,
            HomeConfigs.Over(context),
            NullLogger<LocationService>.Instance,
            new FakeLiveDeviceStates());
    }

    private UpdateUserLocationRequest Fix(double latitude, DateTimeOffset at) =>
        new(latitude, HomeLon, null, 10, null, null, at, DeviceKind.Phone, "install-a", "Pixel 8");

    private Task ReportAwayAsync() => Service().UpdateLocationAsync(userId, null, Fix(AwayLat, now.AddMinutes(-10)));

    [Fact]
    public async Task An_arrival_starts_its_trigger_with_the_capture_time_and_publishes_the_presence_change()
    {
        await ReportAwayAsync();
        published.Clear();

        await Service().UpdateLocationAsync(userId, null, Fix(HomeLat, now));

        fires.Fired.Should().Equal(new ZoneCrossing(geofenceId, Entered: true));
        fires.Fires.Single().OccurredAtUtc.Should().Be(now);
        published.Should().ContainSingle().Which.StateJson.Should().Contain("home");
    }

    [Fact]
    public async Task A_line_dropped_once_the_report_is_saved_loses_neither_the_arrival_nor_the_presence()
    {
        await ReportAwayAsync();
        published.Clear();
        notifier.ClearReceivedCalls();
        using var line = new CancellationTokenSource();
        cancelAfterSave.Line = line;

        await Service(cancelAfterSave).UpdateLocationAsync(userId, null, Fix(HomeLat, now), line.Token);

        line.IsCancellationRequested.Should().BeTrue();
        fires.Fired.Should().Equal(new ZoneCrossing(geofenceId, Entered: true));
        published.Should().ContainSingle().Which.StateJson.Should().Contain("home");
        await notifier.Received(1).NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_line_dropped_once_a_new_reporter_is_saved_still_publishes_its_presence()
    {
        using var line = new CancellationTokenSource();
        cancelAfterSave.Line = line;

        await Service(cancelAfterSave).UpdateLocationAsync(userId, null, Fix(HomeLat, now), line.Token);

        line.IsCancellationRequested.Should().BeTrue();
        published.Should().ContainSingle().Which.StateJson.Should().Contain("home");
    }

    [Fact]
    public async Task A_notification_that_fails_stops_neither_the_triggers_nor_the_other_notifications()
    {
        await ReportAwayAsync();
        published.Clear();
        notifier.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The hub is gone."));

        var report = () => Service().UpdateLocationAsync(userId, null, Fix(HomeLat, now));

        await report.Should().NotThrowAsync();
        fires.Fired.Should().Equal(new ZoneCrossing(geofenceId, Entered: true));
        published.Should().ContainSingle().Which.StateJson.Should().Contain("home");
    }

    private sealed class CancelAfterSave : SaveChangesInterceptor
    {
        public CancellationTokenSource? Line { get; set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Line?.Cancel();
            return ValueTask.FromResult(result);
        }
    }
}
