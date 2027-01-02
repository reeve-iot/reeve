using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorProfileReferenceSourceTests
{
    [Fact]
    public async Task Reads_the_whole_device_reference_by_device_and_by_profile_and_none_for_a_profile_with_no_camera()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var creator = Guid.NewGuid();
        await db.SeedUserAsync(creator);
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "cam", "Cam", "Camera", null, DeviceAvailability.Online, now);
        var other = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "other", "Other", "Camera", null, DeviceAvailability.Online, now);
        var gone = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "gone", "Gone", "Camera", null, DeviceAvailability.Online, now);
        var named = Profile(creator, camera.Id, "Nursery", now);
        var elsewhere = Profile(creator, other.Id, "Elsewhere", now);
        var orphan = Profile(creator, gone.Id, "Orphan", now);
        db.BabyMonitorProfiles.AddRange(named, elsewhere, orphan);
        await db.SaveChangesAsync();
        db.LogicalDevices.Remove(gone);
        await db.SaveChangesAsync();
        var source = new BabyMonitorProfileReferenceSource(db);

        var byDevice = await source.ReadForDeviceAsync(camera.Id, CancellationToken.None);
        var byObject = await source.ReadForObjectsAsync([named.Id], CancellationToken.None);

        byDevice.Should().ContainSingle().Which.Should().Be(
            new DeviceReference("babymonitor", named.Id, "camera", camera.Id, null, null, null, DeviceReferenceKind.Device));
        byObject.Should().Equal(byDevice);
        (await source.ReadForDeviceAsync(other.Id, CancellationToken.None)).Single().ObjectId.Should().Be(elsewhere.Id);
        (await source.ReadForObjectsAsync([orphan.Id], CancellationToken.None)).Should().BeEmpty("a deleted camera leaves nothing to report");
        (await source.ReadForObjectsAsync([Guid.NewGuid()], CancellationToken.None)).Should().BeEmpty();
    }

    private static BabyMonitorProfile Profile(Guid creator, Guid camera, string name, DateTimeOffset now)
    {
        var profile = new BabyMonitorProfile(Guid.NewGuid(), creator, now);
        profile.Configure(new BabyMonitorProfileSettings(name, camera, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now);
        return profile;
    }
}
