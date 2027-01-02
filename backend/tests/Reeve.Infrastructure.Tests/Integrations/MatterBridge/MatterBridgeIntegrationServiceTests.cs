using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Application.Generations;
using System.Linq.Expressions;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Tests.Authorization;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions.Devices;
using Reeve.Tests.Shared;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeIntegrationServiceTests
{
    private readonly Guid actorUserId = Guid.NewGuid();

    private static ReeveDbContext NewDbContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static ReeveDbContext NewCancellationHonouringDbContext() =>
        new CancellationHonouringDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private sealed class CancellationHonouringDbContext(DbContextOptions<ReeveDbContext> options)
        : ReeveDbContext(options)
    {
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    private static IntegrationSettingsStore NewSettingsStore(ReeveDbContext db) =>
        Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

    private sealed record Harness(
        MatterBridgeIntegrationService Service,
        ReeveDbContext Db,
        IntegrationSettingsStore Store,
        IAuthorizationService Authz,
        IMatterBridgeIntegrationHost Host,
        BridgeSessions Sessions,
        FakeReplicaRequests Requests);

    private static Harness Build(bool seedStatusRow = true) => Build(NewDbContext(), seedStatusRow);

    private static Harness Build(ReeveDbContext db, bool seedStatusRow = true, IDeploymentCapabilities? capabilities = null)
    {
        if (seedStatusRow)
        {
            db.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), IntegrationKind.MatterBridge, IntegrationHealthStatus.NotConfigured, null, "Not configured"));
            db.SaveChanges();
        }

        var store = NewSettingsStore(db);
        var authz = PermissionHolder.Of(PermissionCodes.IntegrationsManage);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var host = Substitute.For<IMatterBridgeIntegrationHost>();
        var sessions = new BridgeSessions { Location = new AdapterSessionLocation.Here() };
        var requests = new FakeReplicaRequests();
        authz.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(_ => true));

        var service = new MatterBridgeIntegrationService(
            db, store, authz, clock, host,
            new Reeve.Infrastructure.Tests.Fakes.InMemoryDeviceExposureMetadataStore(db),
            sessions.Registry,
            sessions.Workloads,
            new MatterBridgeLinkRequestHandler(host),
            requests,
            capabilities ?? DeploymentCapabilities.All,
            new InMemoryUserReferences(db),
            NullLogger<MatterBridgeIntegrationService>.Instance,
            StoredViews.Devices(db),
            new StoredBridgeOptions(db),
            NobodySignedIn());
        return new Harness(service, db, store, authz, host, sessions, requests);
    }

    private sealed class InMemoryUserReferences(ReeveDbContext db) : IUserReferences
    {
        public async Task<bool> WriteWhileUserExistsAsync(Guid userId, Func<CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            if (!await db.Users.AnyAsync(user => user.Id == userId, cancellationToken))
                return false;

            await write(cancellationToken);
            return true;
        }
    }

    private static void DenyPermission(IAuthorizationService authz) =>
        PermissionHolder.Grant(authz);

    private static User SeedAdmin(ReeveDbContext db, string userName = "admin")
    {
        var user = new User(Guid.NewGuid(), userName, "Administrator", null, UserStatus.Active, isBuiltInAdministrator: true);
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private static ICurrentUserAccessor NobodySignedIn()
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return currentUser;
    }

    private sealed class StoredBridgeOptions(ReeveDbContext db) : IConfigView<MatterBridgeState>
    {
        public MatterBridgeState TryGet()
        {
            var stored = db.IntegrationSettings.AsNoTracking().SingleOrDefault(setting =>
                setting.IntegrationKey == MatterBridgeWellKnownIds.SettingsKey && setting.SettingKey == "config");
            var options = stored is null
                ? null
                : JsonSerializer.Deserialize<MatterBridgeOptions>(stored.ValueJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return MatterBridgeState.Build(new MatterBridgeRows(options, [], []));
        }
    }

    private static void PutInRoom(ReeveDbContext db, LogicalDevice device, string name)
    {
        var room = new Room(Guid.NewGuid(), Guid.NewGuid(), name, 0, null, DateTimeOffset.UtcNow);
        db.Rooms.Add(room);
        device.AssignRoom(room.Id, DateTimeOffset.UtcNow);
        db.SaveChanges();
    }

    private static LogicalDevice SeedDevice(ReeveDbContext db, Guid id, string name, DeviceType type)
    {
        var pluginInstanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(pluginInstanceId, "virtual-devices", "Owner", true, DateTimeOffset.UtcNow));
        var source = new DeviceSource(pluginInstanceId, "ext-" + id.ToString("N")[..6], type.ToString(), null, DateTimeOffset.UtcNow);
        var device = new LogicalDevice(id, type.ToString(), name, null, source, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(device);
        db.SaveChanges();
        return device;
    }

    [Fact]
    public async Task Every_endpoint_refuses_a_caller_without_an_integrations_code()
    {
        var h = Build();
        DenyPermission(h.Authz);

        await FluentActions.Awaiting(() => h.Service.GetStatusAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(false, null, null, false))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.GetIdentityAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(Guid.NewGuid()))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.GetDevicesAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.SetDeviceExposureAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceExposureRequest(true))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.SetDeviceNameAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceNameRequest("Name"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.SetDeviceOnOffKindAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceOnOffKindRequest("light"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.GetScenesAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.SetSceneExposureAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeSceneExposureRequest(true))).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.ResyncExposureAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.OpenCommissioningWindowAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.RemoveFabricAsync(actorUserId, 2)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => h.Service.RotatePairingCodeAsync(actorUserId)).Should().ThrowAsync<UnauthorizedAccessException>();

        await h.Host.DidNotReceiveWithAnyArgs().RemoveFabricAsync(default, default);
        await h.Host.DidNotReceiveWithAnyArgs().OpenCommissioningWindowAsync(default);
        await h.Host.DidNotReceiveWithAnyArgs().RotatePairingCodeAsync(default);
    }

    public static TheoryData<string> PairingWrites =>
    [
        "configuration", "identity", "commissioning window", "fabric removal", "pairing code",
    ];

    [Theory]
    [MemberData(nameof(PairingWrites))]
    public async Task With_matter_pairing_off_a_pairing_write_is_refused_and_reaches_neither_the_bridge_nor_the_database(string write)
    {
        var h = Build(NewDbContext(), capabilities: DeploymentCapabilities.Off(CapabilitySwitches.MatterPairing));
        var admin = SeedAdmin(h.Db);
        Func<Task> act = write switch
        {
            "configuration" => () => h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(true, null, null, false)),
            "identity" => () => h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id)),
            "commissioning window" => () => h.Service.OpenCommissioningWindowAsync(actorUserId),
            "fabric removal" => () => h.Service.RemoveFabricAsync(actorUserId, 2),
            "pairing code" => () => h.Service.RotatePairingCodeAsync(actorUserId),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        };

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("matter-pairing");

        await h.Authz.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        h.Host.ReceivedCalls().Should().BeEmpty();
        h.Db.AuditEntries.Should().BeEmpty();
        (await h.Db.IntegrationStatuses.SingleAsync()).HealthStatus.Should().Be(IntegrationHealthStatus.NotConfigured);
    }

    [Fact]
    public async Task With_matter_pairing_off_a_device_can_still_be_exposed()
    {
        var h = Build(NewDbContext(), capabilities: DeploymentCapabilities.Off(CapabilitySwitches.MatterPairing));
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Lamp", DeviceType.Light);

        await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true));

        var row = await h.Db.DeviceCloudExposures.SingleAsync(exposure => exposure.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Enable_without_an_identity_falls_back_to_the_primary_admin_and_reloads_no_host_itself()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);

        var status = await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            Enabled: true, InstanceId: "bridge-x", BridgeIdentityId: null, ExposeCoordinators: false));

        status.Config.Enabled.Should().BeTrue();
        status.Config.BridgeIdentityId.Should().Be(admin.Id, "enabling with no identity defaults to the primary admin");
        status.Config.InstanceId.Should().Be("bridge-x");

        var row = await h.Db.IntegrationStatuses.SingleAsync(s => s.Kind == IntegrationKind.MatterBridge);
        row.HealthStatus.Should().Be(IntegrationHealthStatus.ConfiguredNotChecked);
        h.Db.AuditEntries.Should().ContainSingle(a => a.EventType == "integrations.matter-bridge.updated");
    }

    [Fact]
    public async Task A_save_is_recorded_in_the_audit_log_and_never_read_back_as_the_bridges_health()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);

        await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            true, null, null, false));
        await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id));
        var status = await h.Service.GetStatusAsync(actorUserId);

        status.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.ConfiguredNotChecked));
        status.HealthMessage.Should().BeNull("the page shows the health message on every load, long after the save");
        h.Db.AuditEntries.Select(a => a.EventType).Should().BeEquivalentTo(
            ["integrations.matter-bridge.updated", "integrations.matter-bridge.identity-updated"]);
    }

    [Fact]
    public async Task Enabling_reports_configured_not_checked_with_no_last_check_time_because_nothing_checks_the_bridge()
    {
        var db = NewDbContext();
        db.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), IntegrationKind.MatterBridge, IntegrationHealthStatus.Healthy, DateTimeOffset.UtcNow.AddDays(-1), null));
        db.SaveChanges();
        var h = Build(db, seedStatusRow: false);
        SeedAdmin(h.Db);

        var saved = await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            true, null, null, false));
        var read = await h.Service.GetStatusAsync(actorUserId);

        foreach (var status in new[] { saved, read })
        {
            status.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.ConfiguredNotChecked));
            status.LastSuccessfulCheckAtUtc.Should().BeNull();
        }
    }

    [Fact]
    public async Task Disabling_reports_not_configured()
    {
        var h = Build();
        SeedAdmin(h.Db);
        await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            true, null, null, false));

        var status = await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            false, null, null, false));

        status.HealthStatus.Should().Be(nameof(IntegrationHealthStatus.NotConfigured));
        status.LastSuccessfulCheckAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Enable_with_no_users_at_all_is_rejected()
    {
        var h = Build();

        var act = () => h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            true, null, null, false));

        await act.Should().ThrowAsync<IntegrationConfigurationException>().WithMessage("*identity*");
    }

    [Fact]
    public async Task Identity_get_defaults_to_the_primary_admin_and_surfaces_the_security_consequence()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db, "owner");
        var other = new User(Guid.NewGuid(), "guest", "Guest", null, UserStatus.Active, false);
        h.Db.Users.Add(other);
        h.Db.SaveChanges();

        var response = await h.Service.GetIdentityAsync(actorUserId);

        response.SelectedBridgeIdentityId.Should().BeNull("nothing selected yet");
        response.DefaultBridgeIdentityId.Should().Be(admin.Id);
        response.SecurityConsequence.Should().Contain("EVERY device");
        response.Candidates.Should().HaveCount(2);
        response.Candidates.First().IsBuiltInAdministrator.Should().BeTrue("the admin sorts first");
    }

    [Fact]
    public async Task Identity_put_persists_the_selection_and_reloads_no_host_itself()
    {
        var h = Build();
        SeedAdmin(h.Db);
        var chosen = new User(Guid.NewGuid(), "chosen", "Chosen", null, UserStatus.Active, false);
        h.Db.Users.Add(chosen);
        h.Db.SaveChanges();

        var response = await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(chosen.Id));

        response.SelectedBridgeIdentityId.Should().Be(chosen.Id);
        var stored = await h.Store.GetValueAsync<MatterBridgeOptions>(MatterBridgeWellKnownIds.SettingsKey, "config", CancellationToken.None);
        stored!.BridgeIdentityId.Should().Be(chosen.Id);
    }

    [Fact]
    public async Task Identity_put_for_an_unknown_user_is_rejected()
    {
        var h = Build();
        var act = () => h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(Guid.NewGuid()));
        await act.Should().ThrowAsync<IntegrationConfigurationException>().WithMessage("*not a known user*");
    }

    [Fact]
    public async Task Devices_get_lists_only_devices_visible_to_the_bridge_identity_with_their_exposed_flag()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);

        var lightId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        PutInRoom(h.Db, SeedDevice(h.Db, lightId, "Lamp", DeviceType.Light), "Den");
        SeedDevice(h.Db, lockId, "Door", DeviceType.Lock);

        SeedExposure(h.Db, lightId, isExposed: true);

        await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id));

        var response = await h.Service.GetDevicesAsync(actorUserId);

        response.Devices.Should().HaveCount(2);
        response.Devices.Single(d => d.LogicalDeviceId == lightId).IsExposed.Should().BeTrue();
        response.Devices.Single(d => d.LogicalDeviceId == lightId).RoomName.Should().Be("Den");
        response.Devices.Single(d => d.LogicalDeviceId == lockId).IsExposed.Should().BeFalse();
        response.Devices.Select(d => d.FriendlyName).Should().Equal("Door", "Lamp");
        await h.Authz.Received().GetAccessibleDevicesFilterAsync(admin.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Devices_get_reports_what_auto_gives_and_what_a_resync_would_change()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        var plain = Guid.NewGuid();
        var movedToLight = Guid.NewGuid();
        var applied = Guid.NewGuid();
        var overridden = Guid.NewGuid();
        var fan = Guid.NewGuid();
        void Seed(Guid id, string name, DeviceType type, BasicTilePresentation? showsAs = null)
        {
            var device = SeedDevice(h.Db, id, name, type);
            if (showsAs is not { } shown) return;
            device.SetBasicTilePreferences(new BasicTilePreferences(presentsAs: shown), DateTimeOffset.UtcNow);
            h.Db.SaveChanges();
        }

        Seed(plain, "Wall", DeviceType.Switch);
        Seed(movedToLight, "Lamp socket", DeviceType.Switch, BasicTilePresentation.Light);
        Seed(applied, "Pump", DeviceType.Switch, BasicTilePresentation.Outlet);
        Seed(overridden, "Heater", DeviceType.Outlet, BasicTilePresentation.Light);
        Seed(fan, "Fan", DeviceType.Fan);
        SeedExposure(h.Db, applied, isExposed: true, appliedAutoKind: "plug");
        SeedExposure(h.Db, overridden, isExposed: true, onOffKind: "plug");
        await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id));

        var response = await h.Service.GetDevicesAsync(actorUserId);

        var byId = response.Devices.ToDictionary(d => d.LogicalDeviceId);
        (byId[plain].AutoOnOffKind, byId[plain].AutoFollowsShowsAs, byId[plain].PendingAutoOnOffKind, byId[plain].OnOffKind).Should().Be(("switch", false, null, null));
        (byId[movedToLight].AutoOnOffKind, byId[movedToLight].AutoFollowsShowsAs, byId[movedToLight].PendingAutoOnOffKind).Should().Be(("switch", false, "light"));
        (byId[applied].AutoOnOffKind, byId[applied].AutoFollowsShowsAs, byId[applied].PendingAutoOnOffKind).Should().Be(("plug", true, null));
        (byId[overridden].AutoOnOffKind, byId[overridden].PendingAutoOnOffKind, byId[overridden].OnOffKind).Should().Be(("plug", null, "plug"));
        (byId[fan].AutoOnOffKind, byId[fan].AutoFollowsShowsAs, byId[fan].PendingAutoOnOffKind).Should().Be((null, false, null));
    }

    private static string? AppliedAutoKindOf(ReeveDbContext db, Guid deviceId) =>
        MatterBridgeProjection.ReadAppliedAutoKind(db.DeviceCloudExposures.AsNoTracking().SingleOrDefault(row => row.LogicalDeviceId == deviceId)?.MetadataJson);

    private static string? OverrideOf(ReeveDbContext db, Guid deviceId) =>
        MatterBridgeProjection.ReadOnOffKind(db.DeviceCloudExposures.AsNoTracking().SingleOrDefault(row => row.LogicalDeviceId == deviceId)?.MetadataJson);

    private static LogicalDevice SeedShownAs(ReeveDbContext db, string name, DeviceType type, BasicTilePresentation showsAs)
    {
        var device = SeedDevice(db, Guid.NewGuid(), name, type);
        device.SetBasicTilePreferences(new BasicTilePreferences(presentsAs: showsAs), DateTimeOffset.UtcNow);
        db.SaveChanges();
        return device;
    }

    [Fact]
    public async Task Resync_applies_what_shows_as_asks_for_to_every_auto_switch_and_outlet_and_then_rebuilds()
    {
        var h = Build();
        var asLight = SeedShownAs(h.Db, "Lamp socket", DeviceType.Switch, BasicTilePresentation.Light);
        var asOutlet = SeedShownAs(h.Db, "Pump", DeviceType.Switch, BasicTilePresentation.Outlet);
        var overridden = SeedShownAs(h.Db, "Heater", DeviceType.Outlet, BasicTilePresentation.Light);
        var plain = SeedDevice(h.Db, Guid.NewGuid(), "Wall", DeviceType.Switch);
        var notApplicable = SeedDevice(h.Db, Guid.NewGuid(), "Fan", DeviceType.Fan);
        notApplicable.SetBasicTilePreferences(new BasicTilePreferences(presentsAs: BasicTilePresentation.Light), DateTimeOffset.UtcNow);
        h.Db.SaveChanges();
        SeedExposure(h.Db, overridden.Id, isExposed: true, onOffKind: "plug");

        await h.Service.ResyncExposureAsync(actorUserId);

        AppliedAutoKindOf(h.Db, asLight.Id).Should().Be("light");
        AppliedAutoKindOf(h.Db, asOutlet.Id).Should().Be("plug");
        AppliedAutoKindOf(h.Db, overridden.Id).Should().BeNull("an override is the operator's choice and Resync leaves it");
        OverrideOf(h.Db, overridden.Id).Should().Be("plug");
        AppliedAutoKindOf(h.Db, plain.Id).Should().BeNull();
        AppliedAutoKindOf(h.Db, notApplicable.Id).Should().BeNull();
        await h.Host.Received(1).ResyncExposureAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resync_follows_shows_as_back_to_the_types_default()
    {
        var h = Build();
        var device = SeedShownAs(h.Db, "Lamp socket", DeviceType.Switch, BasicTilePresentation.Light);
        await h.Service.ResyncExposureAsync(actorUserId);
        device.SetBasicTilePreferences(null, DateTimeOffset.UtcNow);
        h.Db.SaveChanges();

        await h.Service.ResyncExposureAsync(actorUserId);

        AppliedAutoKindOf(h.Db, device.Id).Should().BeNull();
    }

    [Fact]
    public async Task Choosing_auto_applies_the_kind_shows_as_asks_for_now_and_drops_the_override()
    {
        var h = Build();
        var device = SeedShownAs(h.Db, "Gniazdko", DeviceType.Switch, BasicTilePresentation.Outlet);
        await h.Service.SetDeviceOnOffKindAsync(actorUserId, device.Id, new UpdateMatterBridgeDeviceOnOffKindRequest("light"));

        var auto = await h.Service.SetDeviceOnOffKindAsync(actorUserId, device.Id, new UpdateMatterBridgeDeviceOnOffKindRequest(null));

        AppliedAutoKindOf(h.Db, device.Id).Should().Be("plug");
        OverrideOf(h.Db, device.Id).Should().BeNull();
        (auto.OnOffKind, auto.AutoOnOffKind, auto.AutoFollowsShowsAs, auto.PendingAutoOnOffKind).Should().Be((null, "plug", true, null));
    }

    [Fact]
    public async Task Choosing_an_override_leaves_the_applied_kind_alone()
    {
        var h = Build();
        var device = SeedShownAs(h.Db, "Lamp socket", DeviceType.Switch, BasicTilePresentation.Light);
        SeedExposure(h.Db, device.Id, isExposed: true, appliedAutoKind: "plug");

        var chosen = await h.Service.SetDeviceOnOffKindAsync(actorUserId, device.Id, new UpdateMatterBridgeDeviceOnOffKindRequest("switch"));

        AppliedAutoKindOf(h.Db, device.Id).Should().Be("plug");
        (chosen.OnOffKind, chosen.AutoOnOffKind, chosen.PendingAutoOnOffKind).Should().Be(("switch", "plug", null));
    }

    [Fact]
    public async Task A_device_nobody_applied_anything_to_reports_the_types_default_whatever_its_shows_as_says()
    {
        var h = Build();
        var device = SeedShownAs(h.Db, "Lamp socket", DeviceType.Switch, BasicTilePresentation.Light);

        var shown = await h.Service.SetDeviceExposureAsync(actorUserId, device.Id, new UpdateMatterBridgeDeviceExposureRequest(true));

        (shown.AutoOnOffKind, shown.AutoFollowsShowsAs, shown.PendingAutoOnOffKind).Should().Be(("switch", false, "light"));
    }

    [Fact]
    public async Task Devices_get_excludes_unknown_type_but_includes_coordinator_for_per_device_opt_in()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        var coordId = Guid.NewGuid();
        var unknownId = Guid.NewGuid();
        SeedDevice(h.Db, coordId, "Hub", DeviceType.Coordinator);
        SeedDevice(h.Db, unknownId, "Mystery", DeviceType.Unknown);
        await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id));

        var response = await h.Service.GetDevicesAsync(actorUserId);

        response.Devices.Should().ContainSingle(d => d.LogicalDeviceId == coordId && d.IsCoordinator);
        response.Devices.Should().NotContain(d => d.LogicalDeviceId == unknownId);
    }

    [Fact]
    public async Task Set_device_exposure_round_trips_through_the_shared_isExposed_jsonb_key()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Lamp", DeviceType.Light);

        var result = await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true));

        result.IsExposed.Should().BeTrue();
        var row = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();

        await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(false));
        var after = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        after.MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Set_device_exposure_preserves_other_keys_other_integrations_stored()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        var device = SeedDevice(h.Db, deviceId, "Lamp", DeviceType.Light);
        var existing = JsonDocument.Parse("{\"isExposed\":false,\"googleRoomHint\":\"kitchen\"}");
        h.Db.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, device.PluginInstanceId!.Value, existing, DateTimeOffset.UtcNow));
        h.Db.SaveChanges();

        await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true));

        var row = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();
        row.MetadataJson!.RootElement.GetProperty("googleRoomHint").GetString().Should().Be("kitchen", "the Matter toggle must not clobber the cloud key");
    }

    private static Scene SeedScene(ReeveDbContext db, string name, bool isEnabled = true)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, isEnabled, Guid.NewGuid(), DateTimeOffset.UtcNow);
        db.Scenes.Add(scene);
        db.SaveChanges();
        return scene;
    }

    [Fact]
    public async Task Scenes_default_to_not_exported_and_list_enabled_state()
    {
        var h = Build();
        SeedScene(h.Db, "Movie Night");
        SeedScene(h.Db, "Away", isEnabled: false);

        var response = await h.Service.GetScenesAsync(actorUserId);

        response.Scenes.Should().HaveCount(2);
        response.Scenes.Should().NotBeEmpty().And.OnlyContain(scene => !scene.IsExposed);
        response.Scenes.Single(scene => scene.Name == "Away").IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Set_scene_exposure_for_an_unknown_scene_is_not_found()
    {
        var h = Build();

        await FluentActions.Awaiting(() => h.Service.SetSceneExposureAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeSceneExposureRequest(true)))
            .Should().ThrowAsync<Reeve.Application.Scenes.SceneNotFoundException>();
    }

    [Fact]
    public async Task Set_device_name_round_trips()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);

        var result = await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("Korytarz"));

        result.ExportedName.Should().Be("Korytarz");
        var row = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
    }

    [Fact]
    public async Task Blank_device_name_clears_the_override_back_to_the_reeve_name()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);
        await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("Korytarz"));

        var result = await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("   "));

        result.ExportedName.Should().BeNull();
        var row = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.TryGetProperty("matterBridgeName", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("light", "light")]
    [InlineData(" Plug ", "plug")]
    [InlineData(" Switch ", "switch")]
    public async Task Set_on_off_kind_persists_next_to_the_name(string submitted, string stored)
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);
        await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("Korytarz"));

        var result = await h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest(submitted));

        result.OnOffKind.Should().Be(stored);
        result.ExportedName.Should().Be("Korytarz");
        (await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true))).OnOffKind.Should().Be(stored);
    }

    [Fact]
    public async Task The_switch_on_off_kind_is_accepted_for_an_outlet_too()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Gniazdko", DeviceType.Outlet);

        var result = await h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest("switch"));

        result.OnOffKind.Should().Be("switch");
    }

    [Fact]
    public async Task Blank_on_off_kind_clears_the_override_back_to_the_type_default()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Gniazdko", DeviceType.Outlet);
        await h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest("light"));

        var result = await h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest(null));

        result.OnOffKind.Should().BeNull();
        (await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true))).OnOffKind.Should().BeNull();
    }

    [Theory]
    [InlineData(DeviceType.Switch, "dimmer")]
    [InlineData(DeviceType.Sensor, "light")]
    [InlineData(DeviceType.Light, "plug")]
    [InlineData(DeviceType.Light, "switch")]
    [InlineData(DeviceType.Outlet, "wall")]
    public async Task Set_on_off_kind_with_an_invalid_value_or_device_type_is_refused(DeviceType type, string kind)
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Urządzenie", type);

        await FluentActions.Awaiting(() => h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest(kind)))
            .Should().ThrowAsync<IntegrationConfigurationException>();

        (await h.Db.DeviceCloudExposures.AnyAsync(m => m.LogicalDeviceId == deviceId)).Should().BeFalse();
    }

    [Fact]
    public async Task Set_on_off_kind_for_a_missing_device_is_not_found_like_a_missing_scene()
    {
        var h = Build();

        await FluentActions.Awaiting(() => h.Service.SetDeviceOnOffKindAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceOnOffKindRequest("light")))
            .Should().ThrowAsync<Reeve.Application.Devices.LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task Toggling_exposure_does_not_wipe_the_on_off_kind()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);
        await h.Service.SetDeviceOnOffKindAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceOnOffKindRequest("plug"));

        var toggled = await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true));

        toggled.OnOffKind.Should().Be("plug");
    }

    [Fact]
    public async Task Toggling_exposure_does_not_wipe_the_exported_name()
    {
        var h = Build();
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);
        await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("Korytarz"));

        var toggled = await h.Service.SetDeviceExposureAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceExposureRequest(true));

        toggled.ExportedName.Should().Be("Korytarz");
        var row = await h.Db.DeviceCloudExposures.SingleAsync(m => m.LogicalDeviceId == deviceId);
        row.MetadataJson!.RootElement.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        row.MetadataJson!.RootElement.GetProperty("isExposed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Devices_get_surfaces_the_exported_name_alongside_the_reeve_name()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        var deviceId = Guid.NewGuid();
        SeedDevice(h.Db, deviceId, "Światło Korytarz", DeviceType.Switch);
        await h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(admin.Id));
        await h.Service.SetDeviceNameAsync(actorUserId, deviceId, new UpdateMatterBridgeDeviceNameRequest("Korytarz"));

        var response = await h.Service.GetDevicesAsync(actorUserId);

        var row = response.Devices.Single(d => d.LogicalDeviceId == deviceId);
        row.FriendlyName.Should().Be("Światło Korytarz");
        row.ExportedName.Should().Be("Korytarz");
    }

    [Fact]
    public async Task Open_window_awaits_the_host_and_returns_the_FRESH_window_state_not_the_stale_cache()
    {
        var h = Build();
        var fresh = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:FRESH", ManualPairingCode: "1234-567-8901",
            WindowExpiresAtUtc: "2026-01-01T00:10:00Z");
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Returns(fresh);
        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001));

        var response = await h.Service.OpenCommissioningWindowAsync(actorUserId);

        response!.WindowOpen.Should().BeTrue();
        response.QrCodePayload.Should().Be("MT:FRESH");
        response.ManualPairingCode.Should().Be("1234-567-8901");
        await h.Host.Received(1).OpenCommissioningWindowAsync(Arg.Any<CancellationToken>());
        await h.Host.DidNotReceiveWithAnyArgs().RemoveFabricAsync(default, default);
    }

    [Fact]
    public async Task Remove_fabric_asks_the_host_to_remove_that_index()
    {
        var h = Build();
        await h.Service.RemoveFabricAsync(actorUserId, fabricIndex: 3);

        await h.Host.Received(1).RemoveFabricAsync(3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rotate_awaits_the_host_and_returns_the_NEW_rotated_code_not_the_stale_one()
    {
        var h = Build();
        var rotated = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:ROTATED", ManualPairingCode: "9999-888-7777",
            WindowExpiresAtUtc: "2026-01-01T00:10:00Z");
        h.Host.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).Returns(rotated);

        var response = await h.Service.RotatePairingCodeAsync(actorUserId);

        response!.WindowOpen.Should().BeTrue();
        response.QrCodePayload.Should().Be("MT:ROTATED");
        response.ManualPairingCode.Should().Be("9999-888-7777");
        await h.Host.Received(1).RotatePairingCodeAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unconfirmed_open_is_audited_as_unconfirmed_and_never_answered_from_the_last_known_state()
    {
        var h = Build();
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MatterBridgeCommissioningState?>(
                new MatterBridgeCommandUnconfirmedException("The Matter bridge did not confirm 'open-window'.")));

        await FluentActions
            .Awaiting(() => h.Service.OpenCommissioningWindowAsync(actorUserId))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();

        var audit = h.Db.AuditEntries.Should()
            .ContainSingle(a => a.EventType == "integrations.matter-bridge.window-opened").Subject;
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.TryGetProperty("Confirmed", out var confirmed).Should().BeTrue(
            "the audit must carry an explicit outcome, not just an event name");
        confirmed.GetBoolean().Should().BeFalse(
            "the audit records that the bridge did not confirm the window");
    }

    [Fact]
    public async Task An_unconfirmed_remove_is_audited_with_its_index_and_no_confirmation()
    {
        var h = Build();
        h.Host.RemoveFabricAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new MatterBridgeCommandUnconfirmedException("The Matter bridge did not confirm 'remove-fabric'.")));

        await FluentActions
            .Awaiting(() => h.Service.RemoveFabricAsync(actorUserId, fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();

        var audit = h.Db.AuditEntries.Should()
            .ContainSingle(a => a.EventType == "integrations.matter-bridge.fabric-removed").Subject;
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("FabricIndex").GetInt32().Should().Be(3);
        metadata.RootElement.GetProperty("Confirmed").GetBoolean().Should().BeFalse(
            "the audit records that the bridge did not confirm the removal");
    }

    [Fact]
    public async Task A_caller_cancelled_during_the_wait_is_audited_with_a_token_that_still_works()
    {
        var h = Build(NewCancellationHonouringDbContext());
        using var callerGaveUp = new CancellationTokenSource();
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callerGaveUp.Cancel();
                return Task.FromException<MatterBridgeCommissioningState?>(new OperationCanceledException(callerGaveUp.Token));
            });

        await FluentActions
            .Awaiting(() => h.Service.OpenCommissioningWindowAsync(actorUserId, callerGaveUp.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var audit = h.Db.AuditEntries.Should()
            .ContainSingle(a => a.EventType == "integrations.matter-bridge.window-opened").Subject;
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("Confirmed").GetBoolean().Should().BeFalse(
            "the caller's cancel leaves the outcome unknown, which is what the audit has to say");
    }

    [Fact]
    public async Task A_verb_that_never_ran_writes_no_audit_row()
    {
        var h = Build();
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>())
            .Returns<MatterBridgeCommissioningState?>(_ => throw new InvalidOperationException("not started"));
        h.Host.RemoveFabricAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("not started")));
        h.Host.RotatePairingCodeAsync(Arg.Any<CancellationToken>())
            .Returns<MatterBridgeCommissioningState?>(_ => throw new InvalidOperationException("not started"));

        await FluentActions.Awaiting(() => h.Service.OpenCommissioningWindowAsync(actorUserId))
            .Should().ThrowAsync<IntegrationConfigurationException>();
        await FluentActions.Awaiting(() => h.Service.RemoveFabricAsync(actorUserId, 1))
            .Should().ThrowAsync<IntegrationConfigurationException>();
        await FluentActions.Awaiting(() => h.Service.RotatePairingCodeAsync(actorUserId))
            .Should().ThrowAsync<IntegrationConfigurationException>();

        h.Db.AuditEntries.Should().BeEmpty("a verb that never reached the bridge has no outcome to record");
    }

    [Fact]
    public async Task Open_window_maps_a_not_started_host_to_a_clear_400()
    {
        var h = Build();
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>())
            .Returns<MatterBridgeCommissioningState?>(_ => throw new InvalidOperationException("not started"));

        var act = () => h.Service.OpenCommissioningWindowAsync(actorUserId);
        await act.Should().ThrowAsync<IntegrationConfigurationException>().WithMessage("*not connected*");
    }

    [Fact]
    public async Task Commissioning_codes_are_surfaced_only_while_a_window_is_open()
    {
        var h = Build();
        SeedAdmin(h.Db);

        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:STALE", ManualPairingCode: "1111-111-1111", WindowExpiresAtUtc: "2026-01-01T00:00:00Z"));

        var closed = await h.Service.GetStatusAsync(actorUserId);
        closed.Commissioning!.WindowOpen.Should().BeFalse();
        closed.Commissioning!.QrCodePayload.Should().BeNull();
        closed.Commissioning!.ManualPairingCode.Should().BeNull();
        closed.Commissioning!.Commissioned.Should().BeTrue();

        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:LIVE", ManualPairingCode: "2222-222-2222", WindowExpiresAtUtc: "2026-01-01T00:10:00Z"));

        var open = await h.Service.GetStatusAsync(actorUserId);
        open.Commissioning!.WindowOpen.Should().BeTrue();
        open.Commissioning!.QrCodePayload.Should().Be("MT:LIVE");
        open.Commissioning!.ManualPairingCode.Should().Be("2222-222-2222");
    }

    [Fact]
    public async Task Status_maps_the_fabric_list_with_ecosystem_labels()
    {
        var h = Build();
        SeedAdmin(h.Db);
        h.Host.LastFabricList.Returns(new MatterBridgeFabricList(new[]
        {
            new MatterBridgeFabricDescriptor(1, 0x1349, "1", "iPhone"),
            new MatterBridgeFabricDescriptor(2, 0xABCD, "2", null),
        }));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Fabrics.Should().HaveCount(2);
        status.Fabrics.Single(f => f.FabricIndex == 1).EcosystemName.Should().Be("Apple Home");
        status.Fabrics.Single(f => f.FabricIndex == 2).EcosystemName.Should().BeNull();
    }

    [Fact]
    public async Task Status_preflight_identity_check_passes_on_the_default_admin_even_with_nothing_explicitly_selected()
    {
        var h = Build();
        SeedAdmin(h.Db);

        var status = await h.Service.GetStatusAsync(actorUserId);

        var identity = status.Preflight.Single(p => p.Key == "bridge-identity");
        identity.Status.Should().Be("pass", "the default primary admin is a valid effective identity");
        identity.Category.Should().Be("check");
        identity.Detail.Should().Contain("default");
    }

    [Fact]
    public async Task Status_preflight_identity_check_fails_only_when_no_user_can_be_resolved()
    {
        var h = Build();

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Preflight.Single(p => p.Key == "bridge-identity").Status.Should().Be("fail");
    }

    [Fact]
    public async Task Status_preflight_never_false_fails_ipv6_and_categorises_deployment_guidance()
    {
        var h = Build();
        SeedAdmin(h.Db);

        var status = await h.Service.GetStatusAsync(actorUserId);

        var ipv6 = status.Preflight.Single(p => p.Key == "ipv6");
        ipv6.Status.Should().Be("manual", "the backend can't observe the bridge host's IPv6, only guide the operator");
        ipv6.Category.Should().Be("deployment");

        status.Preflight.Should().Contain(p => p.Key == "firewall" && p.Category == "deployment" && p.Status == "manual");
        status.Preflight.Should().Contain(p => p.Key == "lan-reachable-host" && p.Category == "deployment");
        status.Preflight.Should().NotContain(p => p.Key == "single-node-label");
    }

    [Fact]
    public async Task Status_preflight_ipv6_stays_manual_even_when_enabled()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            Enabled: true, InstanceId: "bridge-x", BridgeIdentityId: admin.Id, ExposeCoordinators: false));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Preflight.Single(p => p.Key == "ipv6").Status.Should().Be("manual");
    }

    private static void SeedExposure(ReeveDbContext db, Guid logicalDeviceId, bool isExposed, string? onOffKind = null, string? appliedAutoKind = null)
    {
        var pluginInstanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(pluginInstanceId, "virtual-devices", "Owner", true, DateTimeOffset.UtcNow));
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["isExposed"] = isExposed,
            [MatterBridgeWellKnownIds.OnOffKindKey] = onOffKind,
            [MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey] = appliedAutoKind,
        }));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(logicalDeviceId, pluginInstanceId, doc, DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    public static TheoryData<AdapterSessionLocation, bool, string, string?> LinkLocations() => new()
    {
        { new AdapterSessionLocation.Here(), true, "pass", null },
        { new AdapterSessionLocation.Here(), false, "fail", "did not start" },
        { new AdapterSessionLocation.At("reeve-backend-1"), false, "pass", "reeve-backend-1" },
        { new AdapterSessionLocation.Nowhere(), false, "fail", "not connected to any backend replica" },
        { new AdapterSessionLocation.NotKnownYet(), false, "manual", "does not know yet" },
    };

    [Theory]
    [MemberData(nameof(LinkLocations))]
    public async Task The_link_check_reads_where_the_bridge_is_connected(
        AdapterSessionLocation location, bool linkRunning, string expected, string? detail)
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        h.Sessions.Location = location;
        h.Host.LinkRunning.Returns(linkRunning);
        await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            Enabled: true, InstanceId: "b1", BridgeIdentityId: admin.Id, ExposeCoordinators: false));

        var item = (await h.Service.GetStatusAsync(actorUserId)).Preflight.Single(p => p.Key == "link-owner");

        item.Status.Should().Be(expected);
        if (detail is null) item.Detail.Should().BeNull();
        else item.Detail.Should().Contain(detail);
    }

    [Fact]
    public async Task Every_link_action_runs_on_the_replica_the_bridge_is_connected_to()
    {
        var h = Build();
        var peer = Substitute.For<IMatterBridgeIntegrationHost>();
        peer.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Returns(OpenWith("MT:OPENED"));
        peer.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).Returns(OpenWith("MT:ROTATED"));
        h.Sessions.Location = new AdapterSessionLocation.At("reeve-backend-1");
        h.Requests.Answer<MatterBridgeLinkRequest, MatterBridgeLinkAnswer>((_, request) =>
            new ReplicaAnswer<MatterBridgeLinkAnswer>.Answered(
                new MatterBridgeLinkRequestHandler(peer).HandleAsync(request, CancellationToken.None).GetAwaiter().GetResult()));

        (await h.Service.OpenCommissioningWindowAsync(actorUserId))!.QrCodePayload.Should().Be("MT:OPENED");
        (await h.Service.RotatePairingCodeAsync(actorUserId))!.QrCodePayload.Should().Be("MT:ROTATED");
        await h.Service.RemoveFabricAsync(actorUserId, fabricIndex: 3);
        await h.Service.ResyncExposureAsync(actorUserId);

        await peer.Received(1).RemoveFabricAsync(3, Arg.Any<CancellationToken>());
        await peer.Received(1).ResyncExposureAsync(Arg.Any<CancellationToken>());
        h.Requests.Asked.Should().HaveCount(4).And.OnlyContain(asked => asked.ReplicaId == "reeve-backend-1");
        h.Host.ReceivedCalls().Should().BeEmpty("the link does not run on this replica");
    }

    [Fact]
    public async Task Gone_nowhere_and_no_answer_tell_the_operator_three_different_things()
    {
        var h = Build();
        h.Sessions.Location = new AdapterSessionLocation.Nowhere();
        var nowhere = (await OpeningTheWindow(h).Should().ThrowAsync<IntegrationConfigurationException>()).Which.Message;

        h.Sessions.Location = new AdapterSessionLocation.At("reeve-backend-1");
        h.Requests.Answer<MatterBridgeLinkRequest, MatterBridgeLinkAnswer>((_, _) => new ReplicaAnswer<MatterBridgeLinkAnswer>.Gone());
        var gone = (await OpeningTheWindow(h).Should().ThrowAsync<IntegrationConfigurationException>()).Which.Message;
        h.Db.AuditEntries.Should().BeEmpty("neither action reached the bridge");

        h.Requests.Answer<MatterBridgeLinkRequest, MatterBridgeLinkAnswer>((_, _) => new ReplicaAnswer<MatterBridgeLinkAnswer>.NoAnswer());
        var noAnswer = (await OpeningTheWindow(h).Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>()).Which.Message;

        new[] { nowhere, gone, noAnswer }.Should().OnlyHaveUniqueItems();
        nowhere.Should().Contain("not connected");
        gone.Should().Contain("not connected").And.Contain("reeve-backend-1");
        noAnswer.Should().Contain("not confirmed");
        h.Db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "integrations.matter-bridge.window-opened",
            "an unanswered action may have been applied, so it is recorded");
    }

    [Fact]
    public async Task An_action_is_refused_as_busy_while_the_location_is_not_known_yet()
    {
        var h = Build();
        h.Sessions.Location = new AdapterSessionLocation.NotKnownYet();

        await OpeningTheWindow(h).Should().ThrowAsync<MatterBridgeLinkBusyException>();

        h.Host.ReceivedCalls().Should().BeEmpty();
        h.Requests.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, null)]
    [InlineData(PermissionCodes.IntegrationsManage, "MT:OPEN")]
    public async Task The_pairing_code_of_an_open_window_is_shown_to_a_manager_and_not_to_a_viewer(string held, string? expected)
    {
        var h = Build();
        PermissionHolder.Grant(h.Authz, held);
        SeedAdmin(h.Db);
        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:OPEN", ManualPairingCode: "MT:OPEN"));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Commissioning!.WindowOpen.Should().BeTrue();
        status.Commissioning.QrCodePayload.Should().Be(expected);
        status.Commissioning.ManualPairingCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, false)]
    [InlineData(PermissionCodes.IntegrationsManage, true)]
    public async Task The_label_a_paired_controller_wrote_is_shown_only_to_a_manager(string held, bool shown)
    {
        var h = Build();
        PermissionHolder.Grant(h.Authz, held);
        SeedAdmin(h.Db);
        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: null, ManualPairingCode: null));
        h.Host.LastFabricList.Returns(new MatterBridgeFabricList(
            [new MatterBridgeFabricDescriptor(1, 0x1349, "1", "Kitchen hub at 192.168.1.20")]));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Fabrics.Should().ContainSingle().Which.Label.Should().Be(shown ? "Kitchen hub at 192.168.1.20" : null);
        status.Preflight.Should().NotBeEmpty();
        status.Preflight.Any(item => item.Detail is not null).Should().Be(shown);
        if (!shown)
        {
            status.HealthMessage.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_viewer_sees_of_the_bridged_devices_and_scenes_only_those_it_may_access()
    {
        var h = Build();
        PermissionHolder.Grant(h.Authz, PermissionCodes.IntegrationsView);
        var admin = SeedAdmin(h.Db);
        var lamp = SeedDevice(h.Db, Guid.NewGuid(), "Lamp", DeviceType.Light);
        var door = SeedDevice(h.Db, Guid.NewGuid(), "Door", DeviceType.Lock);
        var evening = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, admin.Id, DateTimeOffset.UtcNow);
        var away = new Scene(Guid.NewGuid(), "Away", null, null, null, true, admin.Id, DateTimeOffset.UtcNow);
        h.Db.Scenes.AddRange(evening, away);
        await h.Db.SaveChangesAsync();
        h.Authz.GetAccessibleDevicesFilterAsync(actorUserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => device.Id == lamp.Id));
        h.Authz.GetAccessibleScenesFilterAsync(actorUserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<Scene, bool>>>(scene => scene.Id == evening.Id));

        var devices = await h.Service.GetDevicesAsync(actorUserId);
        var scenes = await h.Service.GetScenesAsync(actorUserId);

        devices.Devices.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(lamp.Id);
        scenes.Scenes.Should().ContainSingle().Which.SceneId.Should().Be(evening.Id);
    }

    [Fact]
    public async Task A_viewer_may_change_nothing_about_the_bridge()
    {
        var h = Build();
        PermissionHolder.Grant(h.Authz, PermissionCodes.IntegrationsView);
        Func<Task>[] writes =
        [
            () => h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(false, null, null, false)),
            () => h.Service.GetIdentityAsync(actorUserId),
            () => h.Service.UpdateIdentityAsync(actorUserId, new UpdateMatterBridgeIdentityRequest(Guid.NewGuid())),
            () => h.Service.SetDeviceExposureAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceExposureRequest(true)),
            () => h.Service.SetDeviceNameAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceNameRequest("Name")),
            () => h.Service.SetDeviceOnOffKindAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeDeviceOnOffKindRequest("plug")),
            () => h.Service.SetSceneExposureAsync(actorUserId, Guid.NewGuid(), new UpdateMatterBridgeSceneExposureRequest(true)),
            () => h.Service.ResyncExposureAsync(actorUserId),
            () => h.Service.OpenCommissioningWindowAsync(actorUserId),
            () => h.Service.RotatePairingCodeAsync(actorUserId),
            () => h.Service.RemoveFabricAsync(actorUserId, 1),
        ];

        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        h.Host.ReceivedCalls().Should().BeEmpty();
        h.Db.AuditEntries.Should().BeEmpty();
    }

    private Func<Task> OpeningTheWindow(Harness h) => () => h.Service.OpenCommissioningWindowAsync(actorUserId);

    private static MatterBridgeCommissioningState OpenWith(string code) =>
        new(Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001, QrCodePayload: code);

    [Fact]
    public async Task Status_falls_back_to_the_cached_commissioning_projection_when_this_replica_has_no_link()
    {
        var h = Build();
        SeedAdmin(h.Db);

        h.Host.LastCommissioningState.Returns((MatterBridgeCommissioningState?)null);
        h.Host.LastFabricList.Returns((MatterBridgeFabricList?)null);

        await h.Store.SaveValueAsync(
            MatterBridgeWellKnownIds.SettingsKey,
            MatterBridgeWellKnownIds.CommissioningProjectionKey,
            new MatterBridgeCommissioningState(
                Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Commissioning.Should().NotBeNull("a non-owner must still be able to answer");
        status.Commissioning!.WindowOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Status_prefers_the_live_link_over_the_cached_projection()
    {
        var h = Build();
        SeedAdmin(h.Db);

        await h.Store.SaveValueAsync(
            MatterBridgeWellKnownIds.SettingsKey,
            MatterBridgeWellKnownIds.CommissioningProjectionKey,
            new MatterBridgeCommissioningState(
                Commissioned: false, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Commissioning!.Commissioned.Should().BeTrue("the live link is fresher than any cache");
    }

    [Fact]
    public async Task Status_carries_the_vendor_and_product_ids_the_bridge_reported()
    {
        var h = Build();
        SeedAdmin(h.Db);
        h.Host.LastCommissioningState.Returns(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: false, VendorId: 0xFFF2, ProductId: 0x8005));

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Commissioning!.VendorId.Should().Be(0xFFF2);
        status.Commissioning.ProductId.Should().Be(0x8005);
    }

    [Fact]
    public async Task A_stored_configuration_with_ids_and_a_label_is_still_read_and_saved()
    {
        var h = Build();
        var admin = SeedAdmin(h.Db);
        await h.Store.SaveValueAsync(
            MatterBridgeWellKnownIds.SettingsKey,
            "config",
            new
            {
                Enabled = true,
                InstanceId = "stored-bridge",
                BridgeIdentityId = admin.Id,
                VendorId = 0xFFF2,
                ProductId = 0x8005,
                FabricLabel = "Home",
                ExposeCoordinators = true,
            },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var read = await h.Service.GetStatusAsync(actorUserId);
        var saved = await h.Service.UpdateConfigAsync(actorUserId, new UpdateMatterBridgeConfigRequest(
            true, null, null, true));

        foreach (var status in new[] { read, saved })
        {
            status.Config.Should().Be(new MatterBridgeConfigResponse(true, "stored-bridge", admin.Id, true));
        }
    }

    [Fact]
    public async Task Status_reports_no_commissioning_when_neither_the_link_nor_the_cache_has_one()
    {
        var h = Build();
        SeedAdmin(h.Db);

        h.Host.LastCommissioningState.Returns((MatterBridgeCommissioningState?)null);
        h.Host.LastFabricList.Returns((MatterBridgeFabricList?)null);

        var status = await h.Service.GetStatusAsync(actorUserId);

        status.Commissioning.Should().BeNull("nothing has been reported yet — that is honest, not an error");
    }
}
