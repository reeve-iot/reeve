using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

internal sealed class BabyMonitorViews
{
    private readonly AccessState access;
    private readonly HomeConfig home;

    private BabyMonitorViews(AccessState access, HomeConfig home)
    {
        this.access = access;
        this.home = home;
    }

    public required FakeConfigView<BabyMonitorHousehold> Households { get; init; }

    public required FakeConfigView<DeviceState> Devices { get; init; }

    public required FakePluginConfigView Plugins { get; init; }

    public static async Task<BabyMonitorViews> LoadAsync(ReeveDbContext db)
    {
        var profiles = await db.BabyMonitorProfiles.AsNoTracking().Include(profile => profile.Members).ToListAsync();
        var retired = await db.LogicalDevices.Where(device => device.RetiredAtUtc != null).Select(device => device.Id).ToHashSetAsync();
        var active = await db.Users.Where(user => user.Status == UserStatus.Active).Select(user => user.Id).ToHashSetAsync();
        var snapshots = profiles.Select(profile =>
        {
            var camera = profile.CameraDeviceId is { } id && !retired.Contains(id) ? profile.CameraDeviceId : null;
            return new BabyMonitorProfileSnapshot(
                profile.Id, profile.Name, camera,
                profile.Members.Where(member => active.Contains(member.UserId)).ToDictionary(member => member.UserId, _ => "member"),
                BabyMonitorRules.From(profile) with { CameraDeviceId = camera });
        }).ToArray();
        var plugins = new FakePluginConfigView();
        var instances = await db.PluginInstances.AsNoTracking().ToListAsync();
        plugins.Publish(instances: PluginInstanceState.Build(
            instances.Select(item => (item.Id, item.PluginTypeId, item.IsEnabled, item.ConfigRevision, item.DisplayName)), null));
        return new BabyMonitorViews(AccessViews.Read(db), HomeConfigs.Read(db))
        {
            Households = new FakeConfigView<BabyMonitorHousehold>(new BabyMonitorHousehold(snapshots)),
            Devices = new FakeConfigView<DeviceState>(DeviceState.Load(await DeviceStateLoader.LoadAsync(db, CancellationToken.None))),
            Plugins = plugins,
        };
    }

    public DeviceAccessContextProvider AccessContexts()
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return new DeviceAccessContextProvider(
            AccessViews.Of(access), Substitute.For<IAuthorizationService>(), accessor, HomeConfigs.Of(home),
            NullLogger<DeviceAccessContextProvider>.Instance);
    }

    public BabyMonitorCameraReader CameraReader(ReeveDbContext db, ISystemClock clock) => new(
        Devices, Plugins,
        new DeviceIngestViewCache(ScopeFactoryForTests.Handing(db), clock, new FakeClusterBus(), new DeviceIngestViewPending(), Devices));
}
