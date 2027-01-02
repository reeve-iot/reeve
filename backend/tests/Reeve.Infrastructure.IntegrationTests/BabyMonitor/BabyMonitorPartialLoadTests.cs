using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Changes;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorPartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<BabyMonitorRows> rig = new(ConfigGroup.BabyMonitor, BabyMonitorConfigGroup.Parts);
    private readonly Guid userId = Guid.NewGuid();
    private LogicalDevice camera = null!;

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        db.Users.Add(new User(userId, $"user-{userId:N}", "Parent", null, UserStatus.Active, false));
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        camera = new LogicalDevice(Guid.NewGuid(), "Camera", "Nursery", null, new DeviceSource(pluginId, "cam", "Camera", null, Now), Now);
        db.LogicalDevices.Add(camera);
        var profile = new BabyMonitorProfile(Guid.NewGuid(), userId, Now);
        db.BabyMonitorProfiles.Add(profile);
        db.Entry(profile).Property(row => row.Name).CurrentValue = "Nursery";
        db.Entry(profile).Property(row => row.CameraDeviceId).CurrentValue = camera.Id;
        db.BabyMonitorProfileMembers.Add(new BabyMonitorProfileMember(profile.Id, userId));
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task A_deactivated_member_is_left_out() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        var user = await rig.Db.Users.SingleAsync(row => row.Id == userId);
        rig.Db.Entry(user).Property(row => row.Status).CurrentValue = UserStatus.Disabled;
        await rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_retired_camera_leaves_its_profile() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.Entry(camera).Property(row => row.RetiredAtUtc).CurrentValue = Now;
        return rig.Db.SaveChangesAsync();
    });
}
