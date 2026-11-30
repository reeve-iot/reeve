using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorUseAccessTests
{
    [Fact]
    public async Task A_member_is_refused_a_retired_camera_by_both_the_profile_check_and_the_camera_check()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var member = Guid.NewGuid();
        await db.SeedUserAsync(member);
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "old-cam", "Old", "Camera", null, DeviceAvailability.Online, now);
        var rehome = LogicalDevice.RehomeSource(camera, camera.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1));
        db.LogicalDevices.Add(rehome.Target);
        var profile = new BabyMonitorProfile(Guid.NewGuid(), member, now);
        profile.Configure(new BabyMonitorProfileSettings("Nursery", camera.Id, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now);
        profile.SetMembers([member]);
        db.BabyMonitorProfiles.Add(profile);
        await db.SaveChangesAsync();
        var access = new BabyMonitorUseAccess(db, AccessContexts(db), Substitute.For<ISystemClock>());

        (await access.CheckAsync(member, profile.Id, CancellationToken.None)).Verdict.Should().Be(BabyMonitorUseVerdict.NoCamera);
        (await access.CheckAsync(member, camera.Id, [member], CancellationToken.None)).Should().Be(BabyMonitorUseVerdict.NoCamera);
    }

    private static DeviceAccessContextProvider AccessContexts(ReeveDbContext db)
        => TestAccessContexts.Create(db, Substitute.For<IAuthorizationService>(), Substitute.For<ICurrentUserAccessor>());
}
