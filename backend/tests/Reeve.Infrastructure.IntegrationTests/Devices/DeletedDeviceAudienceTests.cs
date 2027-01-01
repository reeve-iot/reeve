using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeletedDeviceAudienceTests
{
    private readonly DateTimeOffset now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly ILogicalDeviceRealtimeNotifier notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();

    [Fact]
    public async Task Deleting_a_device_tells_only_those_who_could_see_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Deleting_a_device_tells_only_those_who_could_see_it));
        var device = AddDevice(db, "s1");
        var audience = await HideFromOneAsync(db, device.Id);

        await CreateService(db).RemoveAsync(device.Id);

        await AssertRemovalToldAsync(device.Id, audience);
    }

    [Fact]
    public async Task Merging_a_device_away_tells_only_those_who_could_see_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Merging_a_device_away_tells_only_those_who_could_see_it));
        var target = AddDevice(db, "s1");
        var merged = AddDevice(db, "s2");
        var audience = await HideFromOneAsync(db, merged.Id);

        await CreateService(db).MergeAsync(target.Id, merged.Id);

        await AssertRemovalToldAsync(merged.Id, audience);
    }

    [Fact]
    public async Task Removing_the_last_source_tells_only_those_who_could_see_the_device()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_the_last_source_tells_only_those_who_could_see_the_device));
        var device = AddDevice(db, "s1");
        var audience = await HideFromOneAsync(db, device.Id);

        await CreateService(db).RemoveSourceAsync(device.Sources.Single().Id);

        await AssertRemovalToldAsync(device.Id, audience);
        await notifier.Received(1).NotifyPhysicalDeviceRemovedAsync(
            Arg.Is<PhysicalDeviceRemovedEvent>(e => e.LogicalDeviceId == device.Id && e.LogicalDeviceRemoved),
            Arg.Is<DeviceViewers?>(viewers => audience.Matches(viewers)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purging_a_retired_device_tells_only_those_who_could_see_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Purging_a_retired_device_tells_only_those_who_could_see_it));
        var retiredAt = now.AddDays(-40);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, "s1", "Light", "test", retiredAt.AddDays(-1));
        var original = new LogicalDevice(Guid.NewGuid(), "Light", "Old", null, source, retiredAt.AddDays(-1));
        var rehomed = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), retiredAt);
        db.LogicalDevices.AddRange(rehomed.From, rehomed.Target);
        var audience = await HideFromOneAsync(db, rehomed.From.Id);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var purger = new RetiredDevicePurger(db, GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal), [],
            notifier, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Viewers(db), NullLogger<RetiredDevicePurger>.Instance);

        (await purger.PurgeAsync(TimeSpan.FromDays(30), now, CancellationToken.None)).Should().Be(1);

        await AssertRemovalToldAsync(rehomed.From.Id, audience);
    }

    [Fact]
    public async Task Removing_a_users_presence_device_tells_only_those_who_could_see_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_a_users_presence_device_tells_only_those_who_could_see_it));
        var ownerId = Guid.NewGuid();
        db.SeedUser(ownerId);
        var device = AddDevice(db, "phone");
        db.UserPresenceDevices.Add(new UserPresenceDevice(device.Id, ownerId, DeviceKind.Phone, null));
        var audience = await HideFromOneAsync(db, device.Id);
        var removal = new UserPresenceDeviceRemoval(db, Substitute.For<IDeviceModelGate>(), notifier,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Viewers(db));

        await using var transaction = await db.Database.BeginTransactionAsync();
        var removed = await removal.RemoveInTransactionAsync(ownerId, CancellationToken.None);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        await removal.AnnounceRemovedAsync(removed, CancellationToken.None);

        await AssertRemovalToldAsync(device.Id, audience);
    }

    private static DeviceViewerSnapshotProvider Viewers(ReeveDbContext db) => new(AccessViews.Over(db));

    private LogicalDevice AddDevice(ReeveDbContext db, string externalId)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", externalId, null,
            new DeviceSource(pluginId, externalId, "Light", "1.0.0", now), now);
        db.LogicalDevices.Add(device);
        return device;
    }

    private async Task<Audience> HideFromOneAsync(ReeveDbContext db, Guid deviceId)
    {
        var permitted = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        db.SeedUser(permitted);
        db.SeedUser(hidden);
        db.UserRoles.Add(new UserRole(permitted, SeedIds.AdministratorRoleId, now));
        db.UserRoles.Add(new UserRole(hidden, SeedIds.AdministratorRoleId, now));
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(hidden, deviceId, DeviceAccessOverrideMode.Hidden, now));
        await db.SaveChangesAsync();
        return new Audience(permitted, hidden);
    }

    private Task AssertRemovalToldAsync(Guid deviceId, Audience audience) =>
        notifier.Received(1).NotifyLogicalDeviceRemovedAsync(
            Arg.Is<LogicalDeviceRemovedEvent>(e => e.LogicalDeviceId == deviceId),
            Arg.Is<DeviceViewers?>(viewers => audience.Matches(viewers)),
            Arg.Any<CancellationToken>());

    private LogicalDeviceService CreateService(ReeveDbContext db)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(Guid.NewGuid());
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        return new LogicalDeviceService(db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), new TestClock(now),
            notifier, NullLogger<LogicalDeviceService>.Instance, currentUser, authorization, Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            Substitute.For<ISourceRemovalNotifier>(), new NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(),
            new RecordingDefinitionAnnouncer(), PluginViews.Over(db), Viewers(db));
    }

    private sealed record Audience(Guid Permitted, Guid Hidden)
    {
        public bool Matches(DeviceViewers? viewers) =>
            viewers is not null && viewers.UserIds.Contains(Permitted) && !viewers.UserIds.Contains(Hidden);
    }
}
