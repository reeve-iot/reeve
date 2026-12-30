using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Locations;
using Reeve.Contracts;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Locations;

[Collection("InfrastructureIntegration")]
public class LocationServiceDeviceSplitTests
{
    private readonly ReeveDbContext dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly LocationService service;
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public LocationServiceDeviceSplitTests()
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

    private static UpdateUserLocationRequest Request(double latitude, string label, string deviceName, DateTimeOffset at) =>
        new(latitude, 18.6, null, 10, null, null, at, DeviceKind.Phone, label, deviceName);

    [Fact]
    public async Task Two_installations_of_one_user_produce_two_latest_rows()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-b", "Pixel 10", now.AddSeconds(5)), CancellationToken.None);

        var latest = await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None);

        latest.Should().HaveCount(2);
        latest.Select(fix => fix.ReporterLabel).Should().BeEquivalentTo(["install-a", "install-b"]);
        latest.Select(fix => fix.LogicalDeviceId).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        latest.Select(fix => fix.DeviceLabel).Should().OnlyHaveUniqueItems().And.NotContainNulls();
    }

    [Fact]
    public async Task Each_row_reports_the_latest_fix_of_its_own_device()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(54.9, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-b", "Pixel 10", now.AddSeconds(5)), CancellationToken.None);

        var latest = await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None);

        latest.Single(fix => fix.ReporterLabel == "install-a").Latitude.Should().Be(54.9);
        latest.Single(fix => fix.ReporterLabel == "install-b").Latitude.Should().Be(54.2);
    }

    [Fact]
    public async Task History_rows_carry_the_owning_device()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);

        var history = await service.GetUserLocationsAsync(userId, cancellationToken: CancellationToken.None);

        var fix = history.Should().ContainSingle().Subject;
        fix.LogicalDeviceId.Should().NotBeNull();
        fix.DeviceLabel.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task The_latest_single_fix_carries_the_owning_device()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);

        var latest = await service.GetLatestUserLocationAsync(userId, cancellationToken: CancellationToken.None);

        latest.Should().NotBeNull();
        latest!.LogicalDeviceId.Should().NotBeNull();
        latest.DeviceLabel.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Scoping_to_one_user_still_returns_a_row_per_handset()
    {
        var otherUser = Guid.NewGuid();
        dbContext.SeedUser(otherUser);
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-b", "Pixel 10", now), CancellationToken.None);
        await service.UpdateLocationAsync(otherUser, null, Request(54.3, "install-c", "Someone else", now), CancellationToken.None);

        var mine = await service.GetLatestUserLocationsAsync(userId: userId, cancellationToken: CancellationToken.None);

        mine.Should().HaveCount(2);
        mine.Should().NotBeEmpty().And.OnlyContain(fix => fix.UserId == userId);
    }

    [Fact]
    public async Task An_empty_reporter_label_scopes_to_the_unlabelled_device_only()
    {
        await service.UpdateLocationAsync(userId, null,
            new UpdateUserLocationRequest(54.1, 18.6, null, 10, null, null, now, DeviceKind.Phone, null, null),
            CancellationToken.None);
        await service.UpdateLocationAsync(userId, null, Request(54.9, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var unlabelled = await service.GetLatestUserLocationAsync(
            userId, DeviceKind.Phone, string.Empty, CancellationToken.None);
        var anyReporter = await service.GetLatestUserLocationAsync(
            userId, DeviceKind.Phone, null, CancellationToken.None);

        unlabelled!.Latitude.Should().Be(54.1, "the unlabelled device reports its OWN position");
        unlabelled.ReporterLabel.Should().BeNull();
        anyReporter!.Latitude.Should().Be(54.9, "while an absent label still means the freshest of any");
    }

    [Fact]
    public async Task The_device_is_named_after_the_handset_that_created_it()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);

        var device = await dbContext.LogicalDevices.SingleAsync();
        device.FriendlyName.Should().EndWith("Pixel 8");
    }

    [Fact]
    public async Task A_later_report_never_rewrites_the_name()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);

        var device = await dbContext.LogicalDevices.SingleAsync();
        device.Rename("Alex's work phone", now);
        await dbContext.SaveChangesAsync(CancellationToken.None);

        await service.UpdateLocationAsync(userId, null, Request(54.4, "install-a", "Pixel 8 Pro", now.AddMinutes(1)), CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        var reloaded = await dbContext.LogicalDevices.SingleAsync();
        reloaded.FriendlyName.Should().Be("Alex's work phone");
    }

    [Fact]
    public async Task Deleting_the_logical_device_takes_its_fix_off_the_map_until_the_handset_reports_again()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        var deleted = await dbContext.LogicalDevices.SingleAsync();

        dbContext.LogicalDevices.Remove(deleted);
        await dbContext.SaveChangesAsync(CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        (await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None)).Should().BeEmpty();
        (await dbContext.UserPresenceDevices.CountAsync(CancellationToken.None)).Should().Be(0);

        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var fix = (await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None)).Should().ContainSingle().Subject;
        fix.Latitude.Should().Be(54.2);
        fix.LogicalDeviceId.Should().NotBeNull().And.NotBe(deleted.Id);
    }

    [Fact]
    public async Task A_device_that_lost_its_presence_row_gets_it_back_on_its_next_report()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        var device = await dbContext.LogicalDevices.SingleAsync();
        await dbContext.UserPresenceDevices.ExecuteDeleteAsync(CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var fix = (await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None)).Should().ContainSingle().Subject;
        fix.Latitude.Should().Be(54.2);
        fix.LogicalDeviceId.Should().Be(device.Id);
    }

    [Fact]
    public async Task A_presence_row_with_another_label_is_attributed_to_the_reporter_on_its_next_report()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        var device = await dbContext.LogicalDevices.SingleAsync();
        await dbContext.UserPresenceDevices.ExecuteUpdateAsync(
            row => row.SetProperty(presence => presence.ReporterLabel, (string?)null), CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var fix = (await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None)).Should().ContainSingle().Subject;
        fix.Latitude.Should().Be(54.2);
        fix.LogicalDeviceId.Should().Be(device.Id);
        (await dbContext.UserPresenceDevices.SingleAsync()).ReporterLabel.Should().Be("install-a");
    }

    [Fact]
    public async Task The_presence_row_follows_the_reporter_to_the_device_that_now_holds_its_source()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        var first = await dbContext.LogicalDevices.SingleAsync();
        var holder = await MoveSourceToNewDeviceAsync($"phone_{userId}_install-a");

        await service.UpdateLocationAsync(userId, null, Request(54.2, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var fix = (await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None)).Should().ContainSingle().Subject;
        fix.Latitude.Should().Be(54.2);
        fix.LogicalDeviceId.Should().Be(holder);
        (await dbContext.UserPresenceDevices.SingleAsync()).LogicalDeviceId.Should().Be(holder).And.NotBe(first.Id);
    }

    [Fact]
    public async Task A_presence_row_of_another_user_is_never_moved_to_the_reporter()
    {
        var otherUser = Guid.NewGuid();
        dbContext.SeedUser(otherUser);
        await service.UpdateLocationAsync(otherUser, null, Request(54.1, "install-b", "Pixel 10", now), CancellationToken.None);
        var othersDevice = (await dbContext.UserPresenceDevices.SingleAsync()).LogicalDeviceId;
        await service.UpdateLocationAsync(userId, null, Request(54.3, "install-a", "Pixel 8", now), CancellationToken.None);
        var ownDevice = (await dbContext.UserPresenceDevices.SingleAsync(row => row.UserId == userId)).LogicalDeviceId;
        await dbContext.DeviceSources.Where(source => source.ExternalId == $"phone_{userId}_install-a")
            .ExecuteUpdateAsync(source => source.SetProperty(s => s.LogicalDeviceId, othersDevice), CancellationToken.None);
        await dbContext.LogicalDevices.Where(device => device.Id == ownDevice).ExecuteDeleteAsync(CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, Request(54.4, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var row = await dbContext.UserPresenceDevices.SingleAsync();
        (row.LogicalDeviceId, row.UserId, row.ReporterLabel).Should().Be((othersDevice, otherUser, "install-b"));
    }

    [Fact]
    public async Task Restoring_a_presence_row_counts_against_the_reporter_limit()
    {
        for (var reporter = 0; reporter < 10; reporter++)
        {
            await service.UpdateLocationAsync(userId, null, Request(54.1, $"install-{reporter}", "Pixel", now.AddSeconds(reporter)), CancellationToken.None);
        }

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), $"phone_{userId}_spare", "Spare", "Phone", null, DeviceAvailability.Online, now);
        await dbContext.SaveChangesAsync(CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        var report = () => service.UpdateLocationAsync(userId, null, Request(54.2, "spare", "Spare", now.AddMinutes(1)), CancellationToken.None);

        await report.Should().ThrowAsync<LocationReporterLimitException>();
    }

    [Fact]
    public async Task Two_unlabelled_tokens_of_one_user_are_two_reporters_with_their_own_latest_fix()
    {
        var first = await SeedTokenAsync();
        var second = await SeedTokenAsync();

        await service.UpdateLocationAsync(userId, first, Unlabelled(54.1, now.AddMinutes(1)), CancellationToken.None);
        await service.UpdateLocationAsync(userId, second, Unlabelled(54.2, now), CancellationToken.None);

        var latest = await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None);

        latest.Select(fix => fix.Latitude).Should().BeEquivalentTo([54.1, 54.2]);
        latest.Select(fix => fix.LogicalDeviceId).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        (await dbContext.UserPresenceDevices.CountAsync(CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task A_labelled_report_keeps_its_label_whichever_token_sends_it()
    {
        await service.UpdateLocationAsync(userId, await SeedTokenAsync(), Request(54.1, "install-a", "Pixel 8", now), CancellationToken.None);
        await service.UpdateLocationAsync(userId, await SeedTokenAsync(), Request(54.2, "install-a", "Pixel 8", now.AddMinutes(1)), CancellationToken.None);

        var latest = await service.GetLatestUserLocationsAsync(cancellationToken: CancellationToken.None);

        var fix = latest.Should().ContainSingle().Subject;
        (fix.ReporterLabel, fix.Latitude).Should().Be(("install-a", 54.2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reporter_whose_token_ended_no_longer_counts_against_the_limit(bool revoked)
    {
        var ended = await SeedTokenAsync(revoked ? null : now.AddDays(1));
        await service.UpdateLocationAsync(userId, ended, Unlabelled(54.1, now), CancellationToken.None);
        for (var reporter = 1; reporter < 10; reporter++)
        {
            await service.UpdateLocationAsync(userId, null, Request(54.1, $"install-{reporter}", "Pixel", now.AddSeconds(reporter)), CancellationToken.None);
        }

        var later = revoked ? now.AddMinutes(1) : now.AddDays(2);
        if (revoked)
        {
            (await dbContext.PersonalAccessTokens.SingleAsync(token => token.Id == ended, CancellationToken.None)).Revoke(now);
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        else
        {
            systemClock.UtcNow.Returns(later);
        }

        await service.UpdateLocationAsync(userId, await SeedTokenAsync(), Unlabelled(54.3, later), CancellationToken.None);

        (await dbContext.UserPresenceDevices.CountAsync(CancellationToken.None)).Should().Be(11);
    }

    [Fact]
    public async Task A_new_token_at_the_limit_is_refused_while_the_old_token_still_works()
    {
        await service.UpdateLocationAsync(userId, await SeedTokenAsync(), Unlabelled(54.1, now), CancellationToken.None);
        for (var reporter = 1; reporter < 10; reporter++)
        {
            await service.UpdateLocationAsync(userId, null, Request(54.1, $"install-{reporter}", "Pixel", now.AddSeconds(reporter)), CancellationToken.None);
        }

        var newToken = await SeedTokenAsync();
        var report = () => service.UpdateLocationAsync(userId, newToken, Unlabelled(54.3, now.AddMinutes(1)), CancellationToken.None);

        await report.Should().ThrowAsync<LocationReporterLimitException>();
    }

    [Fact]
    public async Task A_token_reporter_device_is_named_after_its_token()
    {
        await service.UpdateLocationAsync(userId, await SeedTokenAsync(), Unlabelled(54.1, now), CancellationToken.None);

        (await dbContext.LogicalDevices.SingleAsync(CancellationToken.None)).FriendlyName.Should().EndWith("(tracker)");
    }

    [Fact]
    public async Task A_device_that_keeps_an_old_spelling_of_the_reporter_keeps_a_presence_row_under_it()
    {
        var oldDevice = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), $"phone_{userId}_ pixel", "Old", "Phone", null, DeviceAvailability.Online, now);
        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(oldDevice.Id, userId, DeviceKind.Phone, "pixel"));
        await dbContext.SaveChangesAsync(CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, Request(54.1, "pixel", "Pixel", now), CancellationToken.None);

        var rows = await dbContext.UserPresenceDevices.ToListAsync(CancellationToken.None);
        rows.Should().HaveCount(2);
        rows.Single(row => row.LogicalDeviceId == oldDevice.Id).ReporterLabel.Should().Be(" pixel");
        rows.Single(row => row.LogicalDeviceId != oldDevice.Id).ReporterLabel.Should().Be("pixel");
    }

    private static UpdateUserLocationRequest Unlabelled(double latitude, DateTimeOffset at) =>
        new(latitude, 18.6, null, 10, null, null, at, DeviceKind.Phone, null, null);

    private async Task<Guid> SeedTokenAsync(DateTimeOffset? expiresAtUtc = null)
    {
        var tokenId = Guid.NewGuid();
        dbContext.PersonalAccessTokens.Add(PersonalAccessToken.Create(
            tokenId, userId, "tracker", tokenId.ToString("N") + tokenId.ToString("N"), tokenId.ToString("N")[..8], now.AddDays(-1), expiresAtUtc));
        await dbContext.SaveChangesAsync(CancellationToken.None);
        return tokenId;
    }

    private async Task<Guid> MoveSourceToNewDeviceAsync(string sourceId)
    {
        var holder = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0x" + Guid.NewGuid().ToString("N")[..8], "Detached", "Phone", null, DeviceAvailability.Online, now);
        await dbContext.SaveChangesAsync(CancellationToken.None);
        await dbContext.DeviceSources.Where(source => source.ExternalId == sourceId)
            .ExecuteUpdateAsync(source => source.SetProperty(s => s.LogicalDeviceId, holder.Id), CancellationToken.None);
        dbContext.ChangeTracker.Clear();
        return holder.Id;
    }
}
