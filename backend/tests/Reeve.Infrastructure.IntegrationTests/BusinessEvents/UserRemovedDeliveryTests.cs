using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class UserRemovedDeliveryTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private DeviceRemovedWorld world = null!;
    private Guid memberId;

    public async ValueTask InitializeAsync()
    {
        world = await DeviceRemovedWorld.StartAsync();
        memberId = Guid.NewGuid();
        await using var db = world.Open();
        db.SeedUser(memberId);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task The_other_domains_remove_what_belonged_to_the_user_and_keep_what_belongs_to_others()
    {
        var owned = await SeedBelongingsAsync();

        await RaiseAsync(new UserRemoved(memberId, [owned.Geofence]));
        await world.AllDeliveredAsync();

        await NothingOfTheUserIsLeftAsync(owned);
    }

    [Fact]
    public async Task A_domain_that_fails_once_is_told_again_while_the_others_are_done()
    {
        var owned = await SeedBelongingsAsync();
        world.Faults.FailReadsOf("user_geofence_signals");

        await RaiseAsync(new UserRemoved(memberId, [owned.Geofence]));
        await Spin.UntilAsync(async () => await ReceiptsAsync() is var done && done.Contains("automations") && done.Contains("devices"), Generous);

        (await SignalsAsync()).Should().HaveCount(3);
        world.Faults.FailReadsOf(null);
        await world.AllDeliveredAsync();
        await NothingOfTheUserIsLeftAsync(owned);
    }

    [Fact]
    public async Task Hearing_of_the_removal_twice_changes_nothing()
    {
        var owned = await SeedBelongingsAsync();
        await RaiseAsync(new UserRemoved(memberId, [owned.Geofence]));
        await world.AllDeliveredAsync();

        await RaiseAsync(new UserRemoved(memberId, [owned.Geofence]));
        await world.AllDeliveredAsync();

        await NothingOfTheUserIsLeftAsync(owned);
    }

    [Fact]
    public async Task Deleting_a_user_ends_the_account_at_once_and_the_rest_follows()
    {
        var owned = await SeedBelongingsAsync();
        Guid adminId;
        await using (var seed = world.Open())
        {
            var admin = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, false);
            seed.Users.Add(admin);
            seed.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DeviceRemovedWorld.Now));
            seed.LocalCredentials.Add(new LocalCredential(memberId, "hash", false, false, DeviceRemovedWorld.Now, null));
            await seed.SaveChangesAsync();
            adminId = admin.Id;
        }

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await Administration(scope.ServiceProvider).DeleteUserAsync(adminId, memberId);
        }

        await using (var db = world.Open())
        {
            (await db.Users.AnyAsync(user => user.Id == memberId)).Should().BeFalse();
            (await db.LocalCredentials.AnyAsync(credential => credential.UserId == memberId)).Should().BeFalse();
        }

        await world.AllDeliveredAsync();
        await NothingOfTheUserIsLeftAsync(owned);
    }

    [Fact]
    public async Task A_folder_asked_for_while_the_user_is_being_deleted_is_refused()
    {
        await using var deleting = world.Open();
        await using var transaction = await deleting.Database.BeginTransactionAsync();
        (await UserRows.LockForDeleteAsync(deleting, memberId, CancellationToken.None)).Should().BeTrue();
        await using var scope = world.Main.CreateAsyncScope();

        var creating = Folders(scope.ServiceProvider).CreateFolderAsync(memberId, new("Late", null, null));
        await world.WaitsForALockOrEndedAsync(creating);
        await deleting.Users.Where(user => user.Id == memberId).ExecuteDeleteAsync();
        await transaction.CommitAsync();

        await FluentActions.Awaiting(() => creating).Should().ThrowAsync<UserNotFoundException>();
        await using var db = world.Open();
        (await db.AutomationFolders.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_a_user_and_choosing_them_for_the_Matter_bridge_at_once_lets_exactly_one_succeed()
    {
        var adminId = await SeedAdministratorAsync();
        await using var holder = world.Open();
        await using var held = await holder.Database.BeginTransactionAsync();
        (await UserRows.LockForDeleteAsync(holder, memberId, CancellationToken.None)).Should().BeTrue();
        await using var deletingScope = world.Main.CreateAsyncScope();
        await using var choosingScope = world.Main.CreateAsyncScope();

        var deleting = Task.Run(() => Administration(deletingScope.ServiceProvider).DeleteUserAsync(adminId, memberId));
        var choosing = Task.Run(() => MatterBridge(choosingScope.ServiceProvider)
            .UpdateIdentityAsync(adminId, new UpdateMatterBridgeIdentityRequest(memberId)));
        await Spin.UntilAsync(
            async () => deleting.IsCompleted || choosing.IsCompleted || await SessionsWaitingForALockAsync() >= 2, Generous);
        await held.RollbackAsync();
        var outcomes = new[] { await Record.ExceptionAsync(() => deleting), await Record.ExceptionAsync(() => choosing) };

        outcomes.Should().ContainSingle(outcome => outcome == null);
        await using var db = world.Open();
        var stored = await IntegrationSettingsStore.ReadValueAsync<MatterBridgeOptions>(
            db, MatterBridgeWellKnownIds.SettingsKey, MatterBridgeOptions.ConfigSettingKey, CancellationToken.None);
        var chosen = stored?.BridgeIdentityId == memberId;
        var stays = await db.Users.AnyAsync(user => user.Id == memberId);
        chosen.Should().Be(stays);
    }

    private async Task<Guid> SeedAdministratorAsync()
    {
        await using var seed = world.Open();
        var admin = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, false);
        seed.Users.Add(admin);
        seed.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DeviceRemovedWorld.Now));
        await seed.SaveChangesAsync();
        return admin.Id;
    }

    private async Task<int> SessionsWaitingForALockAsync()
    {
        await using var db = world.Open();
        return await db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
            .SingleAsync();
    }

    private sealed record Belongings(
        Guid Folder, Guid Device, Guid Geofence, Guid OtherUser, Guid OtherGeofence, Guid OtherAutomation, Guid OtherWorkflow);

    private async Task<Belongings> SeedBelongingsAsync()
    {
        var phone = await world.AddDeviceAsync();
        var otherPhone = await world.AddDeviceAsync();
        await using var db = world.Open();
        var other = Guid.NewGuid();
        db.SeedUser(other);
        await db.SaveChangesAsync();
        var folder = new AutomationFolder(Guid.NewGuid(), "Mine", null, null, memberId, DeviceRemovedWorld.Now);
        var school = new Geofence(Guid.NewGuid(), "School", 52.0, 21.0, 100, memberId);
        var office = new Geofence(Guid.NewGuid(), "Office", 52.1, 21.1, 100, other);
        db.AutomationFolders.Add(folder);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Theirs", null, "{}", null, null, true, other, DeviceRemovedWorld.Now, folder.Id);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(
            Guid.NewGuid(), "Theirs", null, workflow.Id, null, true, false, other, DeviceRemovedWorld.Now, folder.Id);
        db.Automations.Add(automation);
        db.Geofences.AddRange(school, office);
        db.UserPresenceDevices.Add(new UserPresenceDevice(phone.Id, memberId, Reeve.Contracts.DeviceKind.Phone, null));
        db.UserPresenceDevices.Add(new UserPresenceDevice(otherPhone.Id, other, Reeve.Contracts.DeviceKind.Phone, null));
        db.UserGeofenceSignals.AddRange(
            new UserGeofenceSignal(other, school.Id, true, DeviceRemovedWorld.Now),
            new UserGeofenceSignal(memberId, office.Id, true, DeviceRemovedWorld.Now),
            new UserGeofenceSignal(other, office.Id, true, DeviceRemovedWorld.Now));
        await db.SaveChangesAsync();
        return new Belongings(folder.Id, phone.Id, school.Id, other, office.Id, automation.Id, workflow.Id);
    }

    private async Task NothingOfTheUserIsLeftAsync(Belongings owned)
    {
        await using var db = world.Open();
        (await db.AutomationFolders.AnyAsync(folder => folder.Id == owned.Folder)).Should().BeFalse();
        (await db.Automations.AsNoTracking().SingleAsync(automation => automation.Id == owned.OtherAutomation))
            .FolderId.Should().BeNull();
        (await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(workflow => workflow.Id == owned.OtherWorkflow))
            .HostMetadata.Should().BeNull();
        (await db.LogicalDevices.AnyAsync(device => device.Id == owned.Device)).Should().BeFalse();
        (await db.UserPresenceDevices.Select(row => row.UserId).ToListAsync()).Should().Equal(owned.OtherUser);
        (await SignalsAsync()).Should().ContainSingle()
            .Which.Should().Match<UserGeofenceSignal>(row => row.UserId == owned.OtherUser && row.GeofenceId == owned.OtherGeofence);
    }

    private async Task<List<UserGeofenceSignal>> SignalsAsync()
    {
        await using var db = world.Open();
        return await db.UserGeofenceSignals.AsNoTracking().ToListAsync();
    }

    private async Task<List<string>> ReceiptsAsync()
    {
        await using var db = world.Open();
        return await db.Set<BusinessEventReceiptRow>().Select(receipt => receipt.Domain).ToListAsync();
    }

    private async Task RaiseAsync(UserRemoved happened)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, happened);
        await db.SaveChangesAsync();
    }

    private static MatterBridgeIntegrationService MatterBridge(IServiceProvider scope)
    {
        var db = scope.GetRequiredService<ReeveDbContext>();
        var settings = IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var host = Substitute.For<IMatterBridgeIntegrationHost>();
        return new MatterBridgeIntegrationService(db, settings, Substitute.For<IAuthorizationService>(),
            scope.GetRequiredService<ISystemClock>(), host,
            new SqlDeviceExposureMetadataStore(db), Substitute.For<IWorkloadSessionRegistry>(),
            Substitute.For<IApplicationWorkloadLocator>(), new MatterBridgeLinkRequestHandler(host),
            Substitute.For<IReplicaRequests>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            new UserReferences(db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MatterBridgeIntegrationService>.Instance,
            StoredViews.Devices(db),
            new SettableConfigView<Reeve.Infrastructure.Integrations.MatterBridge.Reconciling.MatterBridgeState>(),
            Substitute.For<Reeve.Application.Authorization.ICurrentUserAccessor>());
    }

    private static AutomationFolderService Folders(IServiceProvider scope) =>
        new(scope.GetRequiredService<ReeveDbContext>(), scope.GetRequiredService<WorkflowDbContext>(),
            scope.GetRequiredService<ReeveWorkflow.Editor.IWorkflowEditorTransaction>(), scope.GetRequiredService<ISystemClock>());

    private static AdministrationService Administration(IServiceProvider scope)
    {
        var db = scope.GetRequiredService<ReeveDbContext>();
        var settings = IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);
        return new AdministrationService(db, scope.GetRequiredService<IBusinessEvents>(), scope.GetRequiredService<WorkflowDbContext>(),
            new Pbkdf2PasswordHasher(), new PasswordPolicyValidator(), Substitute.For<IAuthorizationService>(),
            Substitute.For<ISessionStore>(), Substitute.For<IHubCredentialRevocationNotifier>(), scope.GetRequiredService<ISystemClock>(),
            new OidcConfigFromStore(settings), new SignInMethodReader(db, new OidcConfigFromStore(settings)), HomeConfigs.Over(db),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, new UserPresenceDeviceRemoval(db), SignInAudits.Recorded);
    }
}
