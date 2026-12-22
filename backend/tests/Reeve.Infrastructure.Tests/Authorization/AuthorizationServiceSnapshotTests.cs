using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class AuthorizationServiceSnapshotTests : IDisposable
{
    private static readonly Guid Member = Guid.NewGuid();
    private static readonly Guid HiddenDevice = Guid.NewGuid();
    private static readonly Guid HiddenScene = Guid.NewGuid();

    private readonly ReeveDbContext unreachable = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Timeout=5;Pooling=false").Options);

    public void Dispose() => unreachable.Dispose();

    [Fact]
    public async Task Access_is_decided_without_the_database()
    {
        var service = Service(AccessState.Build(new AccessRows(
            [(Member, UserStatus.Active)],
            [(Member, PermissionCodes.DevicesView), (Member, PermissionCodes.ScenesControl)],
            [(Member, HiddenDevice, DeviceAccessOverrideMode.Hidden)], [], [])
        {
            SceneOverrides = [(Member, HiddenScene, SceneAccessOverrideMode.Hidden)],
        }));
        var otherDevice = Guid.NewGuid();

        (await service.GetPermissionCodesAsync(Member)).Should().BeEquivalentTo([PermissionCodes.DevicesView, PermissionCodes.ScenesControl]);
        (await service.GetEffectiveDeviceAccessAsync(Member, HiddenDevice)).CanView.Should().BeFalse();
        (await service.GetEffectiveDeviceAccessAsync(Member, otherDevice)).CanView.Should().BeTrue();
        (await service.FilterViewersAsync([new(Member, HiddenDevice), new(Member, otherDevice)])).Should().Equal(new DeviceViewer(Member, otherDevice));
        (await service.GetPermanentDeviceAccessByUserAsync([Member], HiddenDevice))[Member].CanView.Should().BeFalse();
        (await service.CanAccessSceneAsync(Member, HiddenScene)).Should().BeFalse();
        (await service.CanAccessSceneAsync(Member, Guid.NewGuid())).Should().BeTrue();
    }

    [Fact]
    public async Task A_user_the_snapshot_does_not_know_has_no_rights()
    {
        var service = Service(AccessState.Build(new AccessRows([], [], [], [], [])));

        (await service.GetPermissionCodesAsync(Member)).Should().BeEmpty();
        (await service.GetEffectiveDeviceAccessAsync(Member, HiddenDevice)).CanView.Should().BeFalse();
        (await service.CanAccessSceneAsync(Member, HiddenScene)).Should().BeFalse();
    }

    [Fact]
    public async Task Nothing_is_decided_before_the_access_state_is_loaded()
    {
        var service = Service(null);

        await FluentActions.Awaiting(() => service.GetPermissionCodesAsync(Member)).Should().ThrowAsync<ConfigurationNotLoadedException>();
        await FluentActions.Awaiting(() => service.GetAccessibleDevicesFilterAsync(Member)).Should().ThrowAsync<ConfigurationNotLoadedException>();
        await FluentActions.Awaiting(() => service.GetAccessibleScenesFilterAsync(Member)).Should().ThrowAsync<ConfigurationNotLoadedException>();
    }

    private AuthorizationService Service(AccessState? state) =>
        new(unreachable, AccessViews.Of(state), HomeConfigs.NotServing(), new TestClock(DateTimeOffset.UnixEpoch));
}
