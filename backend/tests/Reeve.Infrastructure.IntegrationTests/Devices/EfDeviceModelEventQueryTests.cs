using System.Linq.Expressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class EfDeviceModelEventQueryTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Events_are_listed_newest_first_and_only_within_retention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var middle = Event(deviceId, Now.AddDays(-2));
        var newest = Event(deviceId, Now.AddHours(-1));
        var expired = Event(deviceId, Now.AddDays(-31));
        var otherDevice = Event(Guid.NewGuid(), Now.AddHours(-1));
        db.DeviceModelEvents.AddRange(middle, newest, expired, otherDevice);
        await db.SaveChangesAsync();

        var read = await Query(db, Now).ReadForDeviceAsync(deviceId, 100, CancellationToken.None);

        read.Select(item => item.Event.Id).Should().Equal(newest.Id, middle.Id);
    }

    [Fact]
    public async Task An_event_exactly_at_the_retention_boundary_is_kept_and_one_just_before_it_is_not()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var boundary = Event(deviceId, Now.AddDays(-30));
        var justBefore = Event(deviceId, Now.AddDays(-30).AddSeconds(-1));
        db.DeviceModelEvents.AddRange(boundary, justBefore);
        await db.SaveChangesAsync();

        var read = await Query(db, Now).ReadForDeviceAsync(deviceId, 100, CancellationToken.None);

        read.Should().ContainSingle().Which.Event.Id.Should().Be(boundary.Id);
    }

    [Fact]
    public async Task The_events_of_a_removed_device_stay_readable_and_a_limit_keeps_the_newest()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var removedDeviceId = Guid.NewGuid();
        var older = Event(removedDeviceId, Now.AddDays(-5));
        var newer = Event(removedDeviceId, Now.AddDays(-4));
        db.DeviceModelEvents.AddRange(older, newer);
        await db.SaveChangesAsync();
        var query = Query(db, Now);

        (await query.ReadDeviceAccessAsync(Guid.NewGuid(), removedDeviceId, CancellationToken.None)).Should().Be(DeviceHistoryAccess.Removed);
        var read = await query.ReadForDeviceAsync(removedDeviceId, 1, CancellationToken.None);

        read.Should().ContainSingle().Which.Event.Id.Should().Be(newer.Id);
    }

    [Fact]
    public async Task A_live_device_is_readable_only_by_a_user_whose_access_filter_admits_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var visibleId = Guid.NewGuid();
        var hiddenId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, visibleId, "ext-visible", "Visible", "Light", null, DeviceAvailability.Online, Now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, hiddenId, "ext-hidden", "Hidden", "Light", null, DeviceAvailability.Online, Now);
        await db.SaveChangesAsync();
        var userId = Guid.NewGuid();
        var authorization = Substitute.For<IAuthorizationService>();
        Expression<Func<LogicalDevice, bool>> filter = device => device.Id == visibleId;
        authorization.GetAccessibleDevicesFilterAsync(userId, Arg.Any<CancellationToken>()).Returns(filter);
        var query = Query(db, Now, authorization);

        (await query.ReadDeviceAccessAsync(userId, visibleId, CancellationToken.None)).Should().Be(DeviceHistoryAccess.Visible);
        (await query.ReadDeviceAccessAsync(userId, hiddenId, CancellationToken.None)).Should().Be(DeviceHistoryAccess.Hidden);
    }

    [Fact]
    public async Task A_device_hidden_by_a_real_override_reads_as_hidden_and_the_others_stay_visible()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var hiddenId = Guid.NewGuid();
        var visibleId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, hiddenId, "ext-hidden", "Hidden", "Light", null, DeviceAvailability.Online, Now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, visibleId, "ext-visible", "Visible", "Light", null, DeviceAvailability.Online, Now);
        var user = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Now));
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, hiddenId, DeviceAccessOverrideMode.Hidden, Now));
        await db.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var query = Query(db, Now, new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock));

        (await query.ReadDeviceAccessAsync(user.Id, hiddenId, CancellationToken.None)).Should().Be(DeviceHistoryAccess.Hidden);
        (await query.ReadDeviceAccessAsync(user.Id, visibleId, CancellationToken.None)).Should().Be(DeviceHistoryAccess.Visible);
    }

    private static EfDeviceModelEventQuery Query(ReeveDbContext db, DateTimeOffset now, IAuthorizationService? authorization = null) =>
        new(db, authorization ?? Substitute.For<IAuthorizationService>(), Options.Create(new DeviceModelOptions { EventRetention = TimeSpan.FromDays(30) }),
            new FixedTimeProvider(now), NullLogger<EfDeviceModelEventQuery>.Instance);

    private static DeviceModelEvent Event(Guid deviceId, DateTimeOffset createdAt) =>
        new(Guid.NewGuid(), deviceId, Guid.NewGuid(), "discovery", "Breaking", null, null, "[]", createdAt);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
