using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Locations;

[Collection("InfrastructureIntegration")]
public class LocationServicePresenceMappingTests
{
    private readonly ReeveDbContext dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly LocationService service;
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public LocationServicePresenceMappingTests()
    {
        dbContext.SeedUser(userId);
        systemClock.UtcNow.Returns(now);
        service = new LocationService(
            dbContext,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new GeofenceFireRig(userId),
            new GeofenceFireRig(userId),
            new StoredGeofences(dbContext),
            systemClock,
            HomeConfigs.Over(dbContext),
            NullLogger<LocationService>.Instance,
            new FakeLiveDeviceStates());
    }

    private UpdateUserLocationRequest Request(DeviceKind deviceKind, string? reporterLabel) =>
        new(55.1111111, 18.111111, null, 100, null, null, now, deviceKind, reporterLabel);

    [Fact]
    public async Task A_report_of_a_deleted_user_leaves_no_presence_device_behind()
    {
        var devices = await dbContext.LogicalDevices.CountAsync();

        var report = () => service.UpdateLocationAsync(Guid.NewGuid(), null, Request(DeviceKind.Phone, null), CancellationToken.None);

        await report.Should().ThrowAsync<Reeve.Application.Administration.UserNotFoundException>();
        dbContext.ChangeTracker.Clear();
        (await dbContext.LogicalDevices.CountAsync()).Should().Be(devices);
        (await dbContext.UserPresenceDevices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Records_one_subject_for_every_casing_of_a_label()
    {
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, "Pixel 8"), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, " PIXEL 8 "), CancellationToken.None);

        var mapping = await dbContext.UserPresenceDevices.SingleAsync();
        mapping.UserId.Should().Be(userId);
        mapping.DeviceKind.Should().Be(DeviceKind.Phone);
        mapping.ReporterLabel.Should().Be("pixel 8");
        var latest = await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None);
        latest.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(mapping.LogicalDeviceId);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Default")]
    [InlineData(ReporterLabels.Unlabelled)]
    public async Task The_default_spelling_is_the_unlabelled_reporter(string spelling)
    {
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, null), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, spelling), CancellationToken.None);

        var mapping = await dbContext.UserPresenceDevices.SingleAsync();
        mapping.ReporterLabel.Should().BeNull();
        (await dbContext.UserLocations.Select(fix => fix.ReporterLabel).ToListAsync()).Should().NotBeEmpty().And.AllSatisfy(label => label.Should().BeNull());
    }

    [Fact]
    public async Task A_new_reporter_past_the_per_user_limit_is_refused_while_known_ones_keep_reporting()
    {
        for (var reporter = 0; reporter < 10; reporter++)
        {
            await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, $"install-{reporter}"), CancellationToken.None);
        }

        var refused = () => service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, "install-10"), CancellationToken.None);
        await refused.Should().ThrowAsync<Reeve.Application.Locations.LocationReporterLimitException>();
        dbContext.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, "install-3"), CancellationToken.None);

        (await dbContext.UserPresenceDevices.CountAsync()).Should().Be(10);
        (await dbContext.UserLocations.CountAsync(fix => fix.ReporterLabel == "install-10")).Should().Be(0);
    }

    [Fact]
    public async Task Records_a_null_label_when_the_reporter_sent_none()
    {
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, null), CancellationToken.None);

        var mapping = await dbContext.UserPresenceDevices.SingleAsync();
        mapping.ReporterLabel.Should().BeNull();

        var device = await dbContext.LogicalDevices
            .SingleAsync(entity => entity.Id == mapping.LogicalDeviceId);
        device.SourceId.Should().Be($"phone_{userId}_default");
    }

    [Fact]
    public async Task Records_the_kind_the_reporter_declared()
    {
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.GpsTracker, null), CancellationToken.None);

        (await dbContext.UserPresenceDevices.SingleAsync()).DeviceKind.Should().Be(DeviceKind.GpsTracker);
    }

    [Fact]
    public async Task Does_not_add_a_second_mapping_on_a_repeat_report()
    {
        var request = Request(DeviceKind.Phone, null);

        await service.UpdateLocationAsync(userId, null, request, CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, request, CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, request, CancellationToken.None);

        (await dbContext.UserPresenceDevices.CountAsync()).Should().Be(
            1,
            "a phone reporting every 60 s must not accumulate mapping rows");
    }

    [Fact]
    public async Task Records_one_subject_per_reporter_when_a_user_has_several_devices()
    {
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Phone, "Pixel 8"), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(DeviceKind.Car, "Van"), CancellationToken.None);

        var mappings = await dbContext.UserPresenceDevices.ToListAsync();
        mappings.Should().HaveCount(2);
        mappings.Select(mapping => mapping.DeviceKind)
            .Should().BeEquivalentTo([DeviceKind.Phone, DeviceKind.Car]);
        mappings.Select(mapping => mapping.ReporterLabel)
            .Should().BeEquivalentTo(["pixel 8", "van"]);
    }
}
