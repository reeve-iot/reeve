using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorUseAccessTests
{
    [Fact]
    public async Task Each_reason_to_refuse_is_told_apart_from_the_state_in_memory()
    {
        var name = $"baby_monitor_access_{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(name);
        var now = DateTimeOffset.UtcNow;
        var member = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        var disabled = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        foreach (var user in new[] { member, hidden, disabled, stranger })
        {
            db.SeedUser(user);
        }

        (await db.Users.SingleAsync(user => user.Id == disabled)).SetStatus(UserStatus.Disabled);
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "cam", "Cam", "Camera", null, DeviceAvailability.Online, now);
        var old = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "old-cam", "Old", "Camera", null, DeviceAvailability.Online, now);
        db.LogicalDevices.Add(LogicalDevice.RehomeSource(old, old.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1)).Target);
        db.UserRoles.Add(new UserRole(member, Persistence.SeedData.SeedIds.PowerUserRoleId, now));
        db.UserRoles.Add(new UserRole(hidden, Persistence.SeedData.SeedIds.PowerUserRoleId, now));
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(hidden, camera.Id, DeviceAccessOverrideMode.Hidden, now));
        var live = Profile("Nursery", camera.Id);
        var retired = Profile("Attic", old.Id);
        db.BabyMonitorProfiles.AddRange(live, retired);
        await db.SaveChangesAsync();
        var views = await BabyMonitorViews.LoadAsync(db);
        var access = new BabyMonitorUseAccess(views.Households, views.AccessContexts(), new TestClock(now));

        await Verdict(member, live.Id, BabyMonitorUseVerdict.Allowed);
        await Verdict(hidden, live.Id, BabyMonitorUseVerdict.CameraNotViewable);
        await Verdict(disabled, live.Id, BabyMonitorUseVerdict.NotMember);
        await Verdict(stranger, live.Id, BabyMonitorUseVerdict.NotMember);
        await Verdict(member, retired.Id, BabyMonitorUseVerdict.NoCamera);
        await Verdict(member, Guid.NewGuid(), BabyMonitorUseVerdict.ProfileMissing);

        BabyMonitorProfile Profile(string profileName, Guid cameraId)
        {
            var profile = new BabyMonitorProfile(Guid.NewGuid(), member, now);
            profile.Configure(new BabyMonitorProfileSettings(profileName, cameraId, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now);
            profile.SetMembers([member, hidden, disabled]);
            return profile;
        }

        async Task Verdict(Guid user, Guid profile, BabyMonitorUseVerdict expected) =>
            (await access.CheckAsync(user, profile, CancellationToken.None)).Should().Be(expected);
    }
}
