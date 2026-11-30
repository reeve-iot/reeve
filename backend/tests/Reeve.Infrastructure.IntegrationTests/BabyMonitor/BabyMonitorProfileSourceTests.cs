using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorProfileSourceTests
{
    private static readonly IOptions<BabyMonitorOptions> EnabledOptions = Options.Create(new BabyMonitorOptions { Enabled = true });

    [Fact]
    public async Task A_retired_camera_loads_as_no_camera_in_the_snapshot_and_its_rules_and_a_live_one_as_itself()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var creator = Guid.NewGuid();
        await db.SeedUserAsync(creator);
        db.SeedHome(SeedIds.HomeId);
        var live = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "live-cam", "Live", "Camera", null, DeviceAvailability.Online, now);
        var old = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "old-cam", "Old", "Camera", null, DeviceAvailability.Online, now);
        var result = LogicalDevice.RehomeSource(old, old.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1));
        db.LogicalDevices.Add(result.Target);
        var liveProfile = Profile(creator, live.Id, "Live room", now);
        var retiredProfile = Profile(creator, old.Id, "Retired room", now);
        db.BabyMonitorProfiles.AddRange(liveProfile, retiredProfile);
        await db.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        await using var provider = services.BuildServiceProvider();
        var household = await new BabyMonitorProfileSource(provider.GetRequiredService<IServiceScopeFactory>(), EnabledOptions).LoadAsync(CancellationToken.None);

        var loaded = household.Profiles.Single(profile => profile.Id == liveProfile.Id);
        loaded.CameraDeviceId.Should().Be(live.Id);
        loaded.Rules.CameraDeviceId.Should().Be(live.Id);
        var retired = household.Profiles.Single(profile => profile.Id == retiredProfile.Id);
        retired.CameraDeviceId.Should().BeNull();
        retired.Rules.CameraDeviceId.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_that_returns_from_retirement_loads_as_itself_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var creator = Guid.NewGuid();
        await db.SeedUserAsync(creator);
        db.SeedHome(SeedIds.HomeId);
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "back-cam", "Back", "Camera", null, DeviceAvailability.Online, now);
        var sourceId = camera.Sources.Single().Id;
        var away = LogicalDevice.RehomeSource(camera, sourceId, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1));
        db.LogicalDevices.Add(away.Target);
        var profile = Profile(creator, camera.Id, "Back room", now);
        db.BabyMonitorProfiles.Add(profile);
        await db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddSingleton(db);
        await using var provider = services.BuildServiceProvider();
        var source = new BabyMonitorProfileSource(provider.GetRequiredService<IServiceScopeFactory>(), EnabledOptions);
        (await source.LoadAsync(CancellationToken.None)).Profiles.Single().CameraDeviceId.Should().BeNull();

        LogicalDevice.RehomeSource(away.Target, sourceId, "Camera", camera, Guid.NewGuid(), now.AddSeconds(2));
        await db.SaveChangesAsync();

        var loaded = (await source.LoadAsync(CancellationToken.None)).Profiles.Single();
        loaded.CameraDeviceId.Should().Be(camera.Id);
        loaded.Rules.CameraDeviceId.Should().Be(camera.Id);
    }

    private static BabyMonitorProfile Profile(Guid creator, Guid camera, string name, DateTimeOffset now)
    {
        var profile = new BabyMonitorProfile(Guid.NewGuid(), creator, now);
        profile.Configure(new BabyMonitorProfileSettings(name, camera, ["cry"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now);
        return profile;
    }
}
