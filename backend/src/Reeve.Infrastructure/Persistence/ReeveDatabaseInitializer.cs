using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

public sealed partial class ReeveDatabaseInitializer(
    ReeveDbContext dbContext,
    IPasswordHasher passwordHasher,
    ISystemClock systemClock,
    IOptions<BootstrapAdminOptions> bootstrapOptions,
    IOptions<DemoModeOptions> demoModeOptions,
    IOptions<MatterBridgeWorkloadTokenOptions> matterBridgeTokenOptions,
    IWorkloadTokenService workloadTokenService,
    DemoSeed demoSeed,
    ILogger<ReeveDatabaseInitializer> logger,
    Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext workloadsDbContext,
    IWorkflowSchemaMigrator workflowSchemaMigrator,
    WorkflowDbContext workflowDbContext,
    DataProtectionKeyBootstrapper dataProtectionKeyBootstrapper,
    IFeatureConfig<IndexesConfig> indexesConfig)
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IPasswordHasher passwordHasher = passwordHasher;
    private readonly ISystemClock systemClock = systemClock;
    private readonly BootstrapAdminOptions bootstrapOptions = bootstrapOptions.Value;
    private readonly DemoModeOptions demoModeOptions = demoModeOptions.Value;
    private readonly MatterBridgeWorkloadTokenOptions matterBridgeTokenOptions = matterBridgeTokenOptions.Value;
    private readonly IWorkloadTokenService workloadTokenService = workloadTokenService;
    private readonly DemoSeed demoSeed = demoSeed;
    private readonly ILogger<ReeveDatabaseInitializer> logger = logger;
    private readonly Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext workloadsDbContext =
        workloadsDbContext ?? throw new ArgumentNullException(nameof(workloadsDbContext));
    private readonly IWorkflowSchemaMigrator workflowSchemaMigrator =
        workflowSchemaMigrator ?? throw new ArgumentNullException(nameof(workflowSchemaMigrator));

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await EnsureMigrationHistoryTablesAsync(cancellationToken);

        var appliedMigrations = (await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();

        await WithoutCommandTimeoutAsync(workflowDbContext, () => workflowSchemaMigrator.MigrateAsync(cancellationToken));

        var pendingMigrations = (await dbContext.Database.GetPendingMigrationsAsync(cancellationToken)).ToArray();

        if (logger.IsEnabled(LogLevel.Information))
        {
            var appliedList = appliedMigrations.Length == 0 ? "<none>" : string.Join(", ", appliedMigrations);
            LogAppliedMigrations(logger, appliedMigrations.Length, appliedList);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var pendingList = pendingMigrations.Length == 0 ? "<none>" : string.Join(", ", pendingMigrations);
            LogPendingMigrations(logger, pendingMigrations.Length, pendingList);
        }

        await WithoutCommandTimeoutAsync(dbContext, () => dbContext.Database.MigrateAsync(cancellationToken));
        await Reeve.Infrastructure.Devices.ChannelDescriptorStartupCheck.RunAsync(dbContext, logger, cancellationToken);
        await dataProtectionKeyBootstrapper.EnsureActiveKeyAsync(cancellationToken);

        await MigrateWorkloadsAsync(cancellationToken);
        await Reeve.Infrastructure.Plugins.PluginTypeIdStartupCheck.RunAsync(dbContext, workloadsDbContext, cancellationToken);

        await EnsureReplicaBootStateTableAsync(cancellationToken);

        await EnsureReferenceDataAsync(cancellationToken);
        if (await EnsureBootstrapAdministratorAsync(cancellationToken) is { } createdAdministratorId)
        {
            await SeedOfficialBlueprintRepositoryAsync(createdAdministratorId, cancellationToken);
            await SeedOfficialResourceIndexAsync(createdAdministratorId, cancellationToken);
        }
        await ReconcileIndexOwnedRepositoryEnabledAsync(cancellationToken);
        await EnsureMatterBridgeWorkloadTokenSeedAsync(cancellationToken);

        if (demoModeOptions.Enabled)
        {
            var demoUserExists = await dbContext.Users
                .AnyAsync(entity => entity.Id == DemoSeed.DemoIds.DemoUserId, cancellationToken);
            if (!demoUserExists)
            {
                await demoSeed.SeedAsync(cancellationToken);
            }
        }
    }

    internal static async Task WithoutCommandTimeoutAsync(DbContext context, Func<Task> migrate)
    {
        var configured = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(0);
        try
        {
            await migrate();
        }
        finally
        {
            context.Database.SetCommandTimeout(configured);
        }
    }

    private async Task EnsureMigrationHistoryTablesAsync(CancellationToken cancellationToken)
    {
        await dbContext.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken);
        await workflowDbContext.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken);
        await workloadsDbContext.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken);
    }

    private async Task MigrateWorkloadsAsync(CancellationToken cancellationToken)
    {
        var pending = (await workloadsDbContext.Database.GetPendingMigrationsAsync(cancellationToken)).ToArray();
        if (logger.IsEnabled(LogLevel.Information))
        {
            var pendingList = pending.Length == 0 ? "<none>" : string.Join(", ", pending);
            LogWorkloadsPendingMigrations(logger, pending.Length, pendingList);
        }

        await WithoutCommandTimeoutAsync(workloadsDbContext, () => workloadsDbContext.Database.MigrateAsync(cancellationToken));

        if (workloadsDbContext.Database.HasPendingModelChanges())
        {
            throw new InvalidOperationException(
                "The workloads model has changes no migration describes. Run "
                + "`dotnet ef migrations add <name> --context WorkloadsDbContext` and commit the result.");
        }
    }

    internal const string ReplicaBootStateTableSql = """
        CREATE SCHEMA IF NOT EXISTS bootstrap;
        CREATE TABLE IF NOT EXISTS bootstrap.replica_boot_state (
            "ReplicaId" character varying(200) NOT NULL,
            "ConsecutiveFailures" integer NOT NULL DEFAULT 0,
            "LastSuccessfulBootUtc" timestamp with time zone NULL,
            "LastFailureUtc" timestamp with time zone NULL,
            "LastFailureReason" character varying(500) NULL,
            "LastSeenLiveUtc" timestamp with time zone NULL,
            CONSTRAINT "PK_replica_boot_state" PRIMARY KEY ("ReplicaId")
        );
        """;

    private async Task EnsureReplicaBootStateTableAsync(CancellationToken cancellationToken) =>
        await dbContext.Database.ExecuteSqlRawAsync(ReplicaBootStateTableSql, cancellationToken);

    private async Task<Guid?> EnsureBootstrapAdministratorAsync(CancellationToken cancellationToken)
    {
        var normalizedUserName = User.NormalizeUserName(bootstrapOptions.UserName);
        var existingUser = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
            .SingleOrDefaultAsync(entity => entity.IsBuiltInAdministrator && entity.NormalizedUserName == normalizedUserName, cancellationToken);

        var now = systemClock.UtcNow;
        var changed = false;
        var created = false;

        if (existingUser is null)
        {
            if (await dbContext.Users.AnyAsync(entity => entity.NormalizedUserName == normalizedUserName, cancellationToken))
            {
                logger.LogWarning(
                    "BootstrapAdmin:UserName '{UserName}' belongs to an account that is not the built-in administrator; it was left unchanged and no bootstrap administrator was created.",
                    bootstrapOptions.UserName);
                return null;
            }

            existingUser = new User(Guid.NewGuid(), bootstrapOptions.UserName, bootstrapOptions.DisplayName, bootstrapOptions.Email, UserStatus.Active, true);
            dbContext.Users.Add(existingUser);
            created = true;
            changed = true;
        }

        if (existingUser.LocalCredential is null)
        {
            var credential = new LocalCredential(existingUser.Id, passwordHasher.HashPassword(bootstrapOptions.InitialPassword), true, true, now, null);
            dbContext.LocalCredentials.Add(credential);
            changed = true;
        }

        if (existingUser.UserRoles.All(entity => entity.RoleId != Role.AdministratorId))
        {
            existingUser.AssignRole(Role.AdministratorId, now);
            changed = true;
        }

        if (existingUser.Status != UserStatus.Active)
        {
            logger.LogWarning(
                "The built-in administrator is {Status}, not Active. A safe-mode replica then admits only other administrators that have a password; see the upgrade notes.",
                existingUser.Status);
        }

        if (changed)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return created ? existingUser.Id : null;
    }

    private async Task EnsureReferenceDataAsync(CancellationToken cancellationToken)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        if (!await dbContext.Homes.AnyAsync(entity => entity.Id == SeedIds.HomeId, cancellationToken))
        {
            dbContext.Homes.Add(new Home(SeedIds.HomeId, "Primary Home", now));
        }

        var freshDatabase = !await dbContext.Users.AnyAsync(cancellationToken);
        var existingPermissions = (await dbContext.Permissions.ToListAsync(cancellationToken))
            .ToDictionary(entity => entity.Code, StringComparer.OrdinalIgnoreCase);
        var newlyInsertedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddMissingPermissions(existingPermissions, newlyInsertedCodes);

        var existingRoleIds = await dbContext.Roles
            .Select(entity => entity.Id)
            .ToHashSetAsync(cancellationToken);
        var newlyCreatedRoleIds = new HashSet<Guid>();

        AddMissingRoles(existingRoleIds, freshDatabase, newlyCreatedRoleIds);

        if (!await dbContext.PluginInstances.AnyAsync(entity => entity.Id == SeedIds.SystemPluginInstanceId, cancellationToken))
        {
            dbContext.PluginInstances.Add(new PluginInstance(SeedIds.SystemPluginInstanceId, SeedIds.SystemPluginTypeId, "System", true, now));
        }

        if (!await dbContext.IntegrationStatuses.AnyAsync(entity => entity.Id == SeedIds.OidcIntegrationStatusId, cancellationToken))
        {
            dbContext.IntegrationStatuses.Add(new IntegrationStatus(SeedIds.OidcIntegrationStatusId, IntegrationKind.Oidc, IntegrationHealthStatus.NotConfigured, null, "Not configured"));
        }

        if (!await dbContext.IntegrationStatuses.AnyAsync(entity => entity.Id == SeedIds.MatterBridgeIntegrationStatusId, cancellationToken))
        {
            dbContext.IntegrationStatuses.Add(new IntegrationStatus(SeedIds.MatterBridgeIntegrationStatusId, IntegrationKind.MatterBridge, IntegrationHealthStatus.NotConfigured, null, "Not configured"));
        }

        if (freshDatabase)
            newlyInsertedCodes.UnionWith(PermissionSeedDefinitions.Select(definition => definition.Code));

        var permissionsByCode = existingPermissions.Values
            .Select(entity => (entity.Code, entity.Id))
            .Concat(PermissionSeedDefinitions.Where(definition => newlyInsertedCodes.Contains(definition.Code) && !existingPermissions.ContainsKey(definition.Code))
                .Select(definition => (definition.Code, definition.Id)))
            .Where(entry => PermissionCodes.All.Contains(entry.Code))
            .ToDictionary(entry => entry.Code, entry => entry.Id, StringComparer.OrdinalIgnoreCase);

        await EnsureRolePermissionSeedsAsync(newlyCreatedRoleIds, newlyInsertedCodes, permissionsByCode, cancellationToken);
    }

    private void AddMissingPermissions(Dictionary<string, Permission> existingPermissions, HashSet<string> newlyInsertedCodes)
    {
        foreach (var definition in PermissionSeedDefinitions)
        {
            if (existingPermissions.TryGetValue(definition.Code, out var existingPermission))
            {
                if (!string.Equals(existingPermission.Description, definition.Description, StringComparison.Ordinal))
                {
                    dbContext.Entry(existingPermission).Property(permission => permission.Description).CurrentValue = definition.Description;
                }
                continue;
            }

            dbContext.Permissions.Add(new Permission(definition.Id, definition.Code, definition.DisplayName, definition.Description, true));
            newlyInsertedCodes.Add(definition.Code);
        }
    }

    private void AddMissingRoles(HashSet<Guid> existingRoleIds, bool freshDatabase, HashSet<Guid> newlyCreatedRoleIds)
    {
        foreach (var definition in RoleSeedDefinitions)
        {
            if (existingRoleIds.Contains(definition.Id))
            {
                if (freshDatabase)
                    newlyCreatedRoleIds.Add(definition.Id);
                continue;
            }

            dbContext.Roles.Add(new Role(definition.Id, definition.Name, definition.Description, definition.IsSystem));
            newlyCreatedRoleIds.Add(definition.Id);
        }
    }

    private async Task EnsureRolePermissionSeedsAsync(
        HashSet<Guid> newlyCreatedRoleIds,
        HashSet<string> newlyInsertedCodes,
        Dictionary<string, Guid> permissionsByCode,
        CancellationToken cancellationToken)
    {
        var changed = false;
        var administratorMappings = await dbContext.RolePermissions
            .Include(entity => entity.Permission)
            .Where(entity => entity.RoleId == SeedIds.AdministratorRoleId)
            .ToListAsync(cancellationToken);
        var validPermissionIds = permissionsByCode.Values.ToHashSet();
        var extraAdministratorMappings = administratorMappings
            .Where(entity => !validPermissionIds.Contains(entity.PermissionId))
            .ToArray();

        if (extraAdministratorMappings.Length > 0)
        {
            dbContext.RolePermissions.RemoveRange(extraAdministratorMappings);
            changed = true;
        }

        var administratorPermissionIds = administratorMappings
            .Except(extraAdministratorMappings)
            .Select(entity => entity.PermissionId)
            .ToHashSet();

        foreach (var permissionId in permissionsByCode.Values)
        {
            if (administratorPermissionIds.Contains(permissionId))
                continue;

            dbContext.RolePermissions.Add(new RolePermission(SeedIds.AdministratorRoleId, permissionId));
            changed = true;
        }

        foreach (var (roleId, permissionCodes) in DefaultRolePermissionSeeds)
        {
            changed |= await SeedDefaultRolePermissionsAsync(roleId, permissionCodes, newlyCreatedRoleIds, newlyInsertedCodes, permissionsByCode, cancellationToken);
        }

        if (changed || dbContext.ChangeTracker.HasChanges())
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<bool> SeedDefaultRolePermissionsAsync(
        Guid roleId,
        string[] permissionCodes,
        HashSet<Guid> newlyCreatedRoleIds,
        HashSet<string> newlyInsertedCodes,
        Dictionary<string, Guid> permissionsByCode,
        CancellationToken cancellationToken)
    {
        var changed = false;
        var existingMappings = await dbContext.RolePermissions
            .Where(entity => entity.RoleId == roleId)
            .ToListAsync(cancellationToken);

        var roleIsNew = newlyCreatedRoleIds.Contains(roleId);
        var expectedPermissionIds = permissionCodes
            .Select(code => permissionsByCode.TryGetValue(code, out var id) ? (Guid?)id : null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();
        var grantablePermissionIds = roleIsNew
            ? expectedPermissionIds
            : permissionCodes
                .Where(newlyInsertedCodes.Contains)
                .Select(code => permissionsByCode.TryGetValue(code, out var id) ? (Guid?)id : null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToHashSet();

        if (roleIsNew)
        {
            var extraMappings = existingMappings
                .Where(m => !expectedPermissionIds.Contains(m.PermissionId))
                .ToArray();

            if (extraMappings.Length > 0)
            {
                dbContext.RolePermissions.RemoveRange(extraMappings);
                changed = true;
            }
        }

        var existingPermissionIds = existingMappings
            .Select(m => m.PermissionId)
            .ToHashSet();

        foreach (var permissionId in grantablePermissionIds)
        {
            if (existingPermissionIds.Contains(permissionId))
                continue;

            dbContext.RolePermissions.Add(new RolePermission(roleId, permissionId));
            changed = true;
        }

        return changed;
    }

    private static readonly IReadOnlyCollection<PermissionSeedDefinition> PermissionSeedDefinitions =
    [
        new(SeedIds.PermissionRoomsViewId, PermissionCodes.RoomsView, "View rooms", "Allows viewing rooms."),
        new(SeedIds.PermissionRoomsManageId, PermissionCodes.RoomsManage, "Manage rooms", "Allows creating, updating and deleting rooms."),
        new(SeedIds.PermissionDevicesViewId, PermissionCodes.DevicesView, "View devices", "Allows viewing devices and their current state."),
        new(SeedIds.PermissionDevicesControlId, PermissionCodes.DevicesControl, "Control devices", "Allows sending commands to devices."),
        new(SeedIds.PermissionDevicesManageId, PermissionCodes.DevicesManage, "Manage devices", "Allows updating device metadata and assignments."),
        new(SeedIds.PermissionUsersManageId, PermissionCodes.UsersManage, "Manage users", "Allows managing users."),
        new(SeedIds.PermissionRolesManageId, PermissionCodes.RolesManage, "Manage roles", "Allows managing roles."),
        new(SeedIds.PermissionPermissionsViewId, PermissionCodes.PermissionsView, "View permissions", "Allows viewing available permissions."),
        new(SeedIds.PermissionIntegrationsManageId, PermissionCodes.IntegrationsManage, "Manage integrations", "Allows configuring integrations."),
        new(SeedIds.PermissionSecretsBindId, PermissionCodes.SecretsBind, "Manage stored secrets", "Allows inventorying and revealing stored plugin and workload secrets, and binding eligible plugin fields to configured providers. Grant only to trusted operators."),
        new(SeedIds.PermissionIntegrationsReadId, PermissionCodes.IntegrationsRead, "Browse marketplace", "Allows browsing the plugin marketplace (read-only). Installing still requires Manage integrations."),
        new(SeedIds.PermissionAuditViewId, PermissionCodes.AuditView, "View audit log", "Allows viewing audit entries."),
        new(SeedIds.PermissionAutomationsManageId, PermissionCodes.AutomationsManage, "Manage automations", "Allows creating, editing, and managing automations and workflows."),
        new(SeedIds.PermissionScenesManageId, PermissionCodes.ScenesManage, "Manage scenes", "Allows creating, editing, and managing scenes."),
        new(SeedIds.PermissionScenesControlId, PermissionCodes.ScenesControl, "Use scenes", "Allows listing and activating scenes, not editing them. Manage scenes includes it."),
        new(SeedIds.PermissionHomeManageId, PermissionCodes.HomeManage, "Manage home", "Allows managing home metadata and location."),
        new(SeedIds.PermissionLocationsViewId, PermissionCodes.LocationsView, "View household locations", "Allows seeing where household members who share their location are, now and in the recent past. Manage home includes it."),
        new(SeedIds.PermissionUtilityViewId, PermissionCodes.UtilityView, "View utility usage and costs", "Allows viewing utility consumption and cost estimates."),
        new(SeedIds.PermissionUtilityManageId, PermissionCodes.UtilityManage, "Manage utility meters and tariffs", "Allows managing utility meters, tariff plans, and cost formulas."),
        new(SeedIds.PermissionDashboardsViewId, PermissionCodes.DashboardsView, "View shared dashboards", "Allows viewing shared dashboards and pinning them."),
        new(SeedIds.PermissionDashboardsEditId, PermissionCodes.DashboardsEdit, "Edit personal dashboards", "Allows creating and editing personal dashboards."),
        new(SeedIds.PermissionDashboardsManageId, PermissionCodes.DashboardsManage, "Manage shared dashboards", "Allows publishing and managing shared dashboards."),
        new(SeedIds.PermissionNotificationsSendId, PermissionCodes.NotificationsSend, "Send notifications", "Allows sending notifications from workflows and UI manually."),
        new(SeedIds.PermissionBlueprintsRepositoriesManageId, PermissionCodes.BlueprintsRepositoriesManage, "Manage blueprint repositories", "Allows adding, removing, configuring, and syncing blueprint repositories."),
        new(SeedIds.PermissionBlueprintsInstallId, PermissionCodes.BlueprintsInstall, "Install blueprints", "Allows browsing and installing workflow blueprints."),
        new(SeedIds.PermissionWidgetsRepositoriesManageId, PermissionCodes.WidgetsRepositoriesManage, "Manage widget repositories", "Allows adding, removing, configuring, and syncing widget repositories."),
        new(SeedIds.PermissionWidgetsInstallId, PermissionCodes.WidgetsInstall, "Install widgets", "Allows browsing and installing dashboard widgets."),
        new(new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"), PermissionCodes.WorkflowsVersionsRollback, "Rollback workflow versions", "Allows rolling back workflows to previous versions."),
        new(SeedIds.PermissionWorkflowsScriptingId, PermissionCodes.WorkflowsScripting, "Execute scripting blocks", "Allows authoring and executing workflows that contain arbitrary-code blocks (e.g. C# Script). Restricted to high-trust roles."),
        new(SeedIds.PermissionHelpersManageId, PermissionCodes.HelpersManage, "Manage helpers", "Allows reading, creating, updating, and deleting helper entities."),
        new(SeedIds.PermissionWorkloadsApproveId, PermissionCodes.WorkloadsApprove, "Approve workloads", "Allows approving privileged workload (sidecar) deployment installs, changing workload-provider settings, forcing adoption, and flipping dangerous workload toggles. Effectively grants node-root-equivalent authority over the host — grant only to fully trusted administrators."),
        new(SeedIds.PermissionDevicesOnboardId, PermissionCodes.DevicesOnboard, "Onboard devices", "Allows onboarding new devices (e.g. commissioning Matter devices from a phone). Restricted to trusted administrators."),
        new(SeedIds.PermissionEgressViewId, PermissionCodes.EgressView, "View egress allowlist and log", "Allows viewing the DB-backed egress allowlist and the blocked-egress log."),
        new(SeedIds.PermissionEgressManageId, PermissionCodes.EgressManage, "Manage egress allowlist", "Allows adding, toggling, and removing egress allowlist entries and unblocking blocked egress targets. Node-egress-sensitive — restrict to trusted administrators."),
        new(SeedIds.PermissionGeofencesViewId, PermissionCodes.GeofencesView, "View geofences", "Allows seeing the household's geofences — the named places presence triggers fire on. Required to read them anywhere: the map, the dashboard map widget, and the geofence-trigger picker."),
        new(SeedIds.PermissionGeofencesManageId, PermissionCodes.GeofencesManage, "Manage geofences", "Allows creating, editing, and deleting geofences. Granted alongside \"View geofences\", which every route on the controller also requires."),
        new(SeedIds.PermissionCamerasMediaViewId, PermissionCodes.CamerasMediaView, "View camera media diagnostics", "Allows viewing the media plane's deployment state, registered camera paths, live sessions and the encoder probe."),
        new(SeedIds.PermissionCamerasMediaManageId, PermissionCodes.CamerasMediaManage, "Manage camera media transports", "Allows turning the media plane's WebRTC, fMP4 and transcoding rungs off household-wide. Restrict to trusted administrators."),
        new(SeedIds.PermissionBabyMonitorManageId, PermissionCodes.BabyMonitorManage, "Manage baby monitor profiles", "Allows creating, editing and deleting baby monitor profiles and choosing who may use them.")
    ];

    internal static IReadOnlyCollection<string> SeededPermissionCodes { get; } =
        PermissionSeedDefinitions.Select(definition => definition.Code).ToArray();

    private static readonly IReadOnlyCollection<RoleSeedDefinition> RoleSeedDefinitions =
    [
        new(SeedIds.AdministratorRoleId, "Administrator", "Full household administration rights.", true),
        new(SeedIds.HouseholdMemberRoleId, "Household Member", "Default room and device access for household members.", false),
        new(SeedIds.ReadOnlyViewerRoleId, "Read-only Viewer", "Can view rooms, devices, and shared dashboards. No control permissions.", false),
        new(SeedIds.FamilyMemberRoleId, "Family Member", "Can view and control devices, use scenes, and view dashboards.", false),
        new(SeedIds.PowerUserRoleId, "Power User", "Can manage automations, dashboards, and utilities in addition to Family Member permissions.", false),
        new(SeedIds.GuestRoleId, "Guest", "Limited access: can view and control specific devices. Typically used with time windows.", false)
    ];

    private static readonly IReadOnlyDictionary<Guid, string[]> DefaultRolePermissionSeeds = new Dictionary<Guid, string[]>
    {
        [SeedIds.HouseholdMemberRoleId] =
        [
            PermissionCodes.RoomsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
            PermissionCodes.ScenesControl,
            PermissionCodes.UtilityView,
            PermissionCodes.LocationsView,
            PermissionCodes.GeofencesView,
            PermissionCodes.DashboardsView
        ],
        [SeedIds.ReadOnlyViewerRoleId] =
        [
            PermissionCodes.RoomsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DashboardsView,
            PermissionCodes.GeofencesView
        ],
        [SeedIds.FamilyMemberRoleId] =
        [
            PermissionCodes.RoomsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
            PermissionCodes.ScenesControl,
            PermissionCodes.DashboardsView,
            PermissionCodes.DashboardsEdit,
            PermissionCodes.GeofencesView,
            PermissionCodes.LocationsView
        ],
        [SeedIds.PowerUserRoleId] =
        [
            PermissionCodes.RoomsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
            PermissionCodes.ScenesManage,
            PermissionCodes.ScenesControl,
            PermissionCodes.AutomationsManage,
            PermissionCodes.GeofencesView,
            PermissionCodes.GeofencesManage,
            PermissionCodes.LocationsView,
            PermissionCodes.HelpersManage,
            PermissionCodes.DashboardsView,
            PermissionCodes.DashboardsEdit,
            PermissionCodes.DashboardsManage,
            PermissionCodes.UtilityView,
            PermissionCodes.UtilityManage,
            PermissionCodes.BlueprintsInstall,
            PermissionCodes.WorkflowsVersionsRollback,
            PermissionCodes.EgressView,
            PermissionCodes.BabyMonitorManage,
            PermissionCodes.CamerasMediaView
        ],
        [SeedIds.GuestRoleId] =
        [
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl
        ]
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Workloads pending migrations ({Count}): {Migrations}")]
    private static partial void LogWorkloadsPendingMigrations(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "EF Core applied migrations ({Count}): {Migrations}")]
    private static partial void LogAppliedMigrations(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "EF Core pending migrations ({Count}): {Migrations}")]
    private static partial void LogPendingMigrations(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded the Matter-bridge workload gateway token (instance {InstanceId}, prefix {Prefix}).")]
    private static partial void LogGatewayTokenSeeded(ILogger logger, Guid instanceId, string prefix);

    private sealed record PermissionSeedDefinition(Guid Id, string Code, string DisplayName, string Description);

    private sealed record RoleSeedDefinition(Guid Id, string Name, string Description, bool IsSystem);

    private const string OfficialBlueprintsUrl = "https://github.com/reeve-iot/reeve-blueprints";

    private async Task SeedOfficialBlueprintRepositoryAsync(Guid administratorId, CancellationToken cancellationToken)
    {
        if (await dbContext.BlueprintRepositories.AnyAsync(r => r.Url == OfficialBlueprintsUrl, cancellationToken))
            return;

        var officialRepo = new BlueprintRepository(
            Guid.NewGuid(),
            "Reeve Official Blueprints",
            OfficialBlueprintsUrl,
            "main",
            "/",
            null,
            true,
            BlueprintTrustLevel.Verified,
            administratorId,
            systemClock.UtcNow);

        dbContext.BlueprintRepositories.Add(officialRepo);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureMatterBridgeWorkloadTokenSeedAsync(CancellationToken cancellationToken)
    {
        var rawToken = matterBridgeTokenOptions.WorkloadToken?.Trim();
        if (string.IsNullOrEmpty(rawToken))
        {
            return;
        }

        try
        {
            var info = await workloadTokenService.EnsureSeededTokenAsync(
                MatterBridgeWellKnownIds.MatterBridge, rawToken, cancellationToken);
            LogGatewayTokenSeeded(logger, info.InstanceId, info.Prefix);
        }
        catch (ArgumentException ex)
        {
            logger.LogError(ex,
                "The provisioned Matter-bridge workload token is malformed; the bridge will not be able to authenticate " +
                "until the token Secret is corrected. (The raw token is never logged.)");
        }
        catch (WorkloadSeedTokenRetiredException ex)
        {
            logger.LogError(
                "The provisioned Matter-bridge workload token ({Prefix}…) was revoked or rotated away; it stays retired and the bridge " +
                "will not be able to authenticate. Put a new token in the bridge's token Secret and restart the backend.",
                ex.Prefix);
        }
    }

    private async Task SeedOfficialResourceIndexAsync(Guid administratorId, CancellationToken cancellationToken)
    {
        if (indexesConfig.IsManaged)
            return;

        if (await dbContext.ResourceIndexes.AnyAsync(i => i.Url.Contains("reeve-index"), cancellationToken))
            return;

        var officialIndex = new ResourceIndex(
            Guid.NewGuid(),
            "Reeve Official Index",
            SeedIds.OfficialIndexUrl,
            "main",
            priority: 100,
            credentialId: null,
            administratorId,
            systemClock.UtcNow);

        officialIndex.UpdateSettings(officialIndex.Name, officialIndex.Priority, credentialId: null, enabled: true);

        dbContext.ResourceIndexes.Add(officialIndex);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReconcileIndexOwnedRepositoryEnabledAsync(CancellationToken cancellationToken)
    {
        var indexEnabledById = await dbContext.ResourceIndexes
            .Select(i => new { i.Id, i.Enabled })
            .ToDictionaryAsync(i => i.Id, i => i.Enabled, cancellationToken);
        if (indexEnabledById.Count == 0)
            return;

        if (indexesConfig.IsManaged && indexesConfig.TryGet() is { } declared)
        {
            foreach (var id in indexEnabledById.Keys.ToList())
                indexEnabledById[id] = declared.Indexes.FirstOrDefault(i => i.Id == id)?.Enabled ?? false;
        }

        var changed = false;

        var ownedPlugins = await dbContext.PluginRepositories
            .Where(r => r.OwnerIndexId != null)
            .ToListAsync(cancellationToken);
        changed |= ReconcilePluginRepositories(ownedPlugins, indexEnabledById);

        var ownedBlueprints = await dbContext.BlueprintRepositories
            .Where(r => r.OwnerIndexId != null)
            .ToListAsync(cancellationToken);
        changed |= ReconcileBlueprintRepositories(ownedBlueprints, indexEnabledById);

        var ownedWidgets = await dbContext.WidgetRepositories
            .Where(r => r.OwnerIndexId != null)
            .ToListAsync(cancellationToken);
        changed |= ReconcileWidgetRepositories(ownedWidgets, indexEnabledById);

        if (changed)
            await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool ReconcilePluginRepositories(List<PluginRepository> repositories, Dictionary<Guid, bool> indexEnabledById)
    {
        var changed = false;
        foreach (var repo in repositories)
        {
            if (indexEnabledById.TryGetValue(repo.OwnerIndexId!.Value, out var enabled) && repo.IsEnabled != enabled)
            {
                repo.SetEnabled(enabled);
                changed = true;
            }
        }

        return changed;
    }

    private static bool ReconcileBlueprintRepositories(List<BlueprintRepository> repositories, Dictionary<Guid, bool> indexEnabledById)
    {
        var changed = false;
        foreach (var repo in repositories)
        {
            if (indexEnabledById.TryGetValue(repo.OwnerIndexId!.Value, out var enabled) && repo.Enabled != enabled)
            {
                repo.UpdateSettings(null, null, null, null, enabled: enabled);
                changed = true;
            }
        }

        return changed;
    }

    private static bool ReconcileWidgetRepositories(List<WidgetRepository> repositories, Dictionary<Guid, bool> indexEnabledById)
    {
        var changed = false;
        foreach (var repo in repositories)
        {
            if (indexEnabledById.TryGetValue(repo.OwnerIndexId!.Value, out var enabled) && repo.Enabled != enabled)
            {
                repo.SetEnabled(enabled);
                changed = true;
            }
        }

        return changed;
    }
}
