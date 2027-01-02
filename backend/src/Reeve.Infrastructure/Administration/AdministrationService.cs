using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application;
using Reeve.Application.Authorization;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Common;
using Reeve.Application.Devices;
using Reeve.Application.Locations;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Automations;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Administration;

public sealed class AdministrationService(
    ReeveDbContext dbContext,
    IBusinessEvents events,
    ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb,
    ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction,
    IPasswordHasher passwordHasher,
    IPasswordPolicyValidator passwordPolicyValidator,
    IAuthorizationService authorizationService,
    ISessionStore sessionStore,
    IHubCredentialRevocationNotifier hubCredentialRevocations,
    ISystemClock systemClock,
    IOidcSettingsReader oidcSettings,
    ISignInMethodReader signInMethodReader,
    IFeatureConfig<HomeConfig> homeConfig,
    IDeploymentCapabilities capabilities,
    IUserPresenceDeviceRemoval presenceDevices,
    SignInAudit signInAudit,
    ILogger<AdministrationService>? logger = null) : IAdministrationService
{
    private const string TimeWindowFormat = "HH:mm";
    private const string UsersAuditCategory = "users";
    private const string RoleNameTakenMessage = "A role with the same name already exists.";

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb = workflowDb;
    private readonly ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction = workflowTransaction;
    private readonly IPasswordHasher passwordHasher = passwordHasher;
    private readonly IPasswordPolicyValidator passwordPolicyValidator = passwordPolicyValidator;
    private readonly IAuthorizationService authorizationService = authorizationService;
    private readonly ISessionStore sessionStore = sessionStore;
    private readonly IHubCredentialRevocationNotifier hubCredentialRevocations = hubCredentialRevocations;
    private readonly IFeatureConfig<HomeConfig> homeConfig = homeConfig;
    private readonly IDeploymentCapabilities capabilities = capabilities;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IOidcSettingsReader oidcSettings = oidcSettings;
    private readonly ISignInMethodReader signInMethodReader = signInMethodReader;
    private readonly ILogger logger = logger ?? NullLogger<AdministrationService>.Instance;

    public async Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);

        var users = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role)
            .Include(entity => entity.ExternalIdentityLinks)
            .OrderBy(entity => entity.DisplayName)
            .ToListAsync(cancellationToken);

        return users.Select(MapUser).ToArray();
    }

    public async Task<AdminUserResponse> CreateUserAsync(Guid actorUserId, CreateAdminUserRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Creating a user is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);

        var normalizedUserName = User.NormalizeUserName(request.UserName);
        if (await dbContext.Users.AnyAsync(entity => entity.NormalizedUserName == normalizedUserName, cancellationToken))
        {
            throw new ArgumentException("A user with the same user name already exists.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            ValidateEmailFormat(request.Email);
            await EnsureEmailUniqueAsync(request.Email, excludeUserId: null, cancellationToken);
        }

        var roleIds = request.RoleIds is { Count: > 0 } ? request.RoleIds.Distinct().ToArray() : [SeedIds.HouseholdMemberRoleId];
        var roles = await dbContext.Roles.Where(entity => roleIds.Contains(entity.Id)).ToListAsync(cancellationToken);
        if (roles.Count != roleIds.Length)
        {
            throw new ArgumentException("One or more roles do not exist.", nameof(request));
        }

        var requestedPermissionCodes = await dbContext.RolePermissions
            .Where(rp => roleIds.Contains(rp.RoleId))
            .Join(dbContext.Permissions, rp => rp.PermissionId, p => p.Id, (rp, p) => p.Code)
            .Distinct()
            .ToListAsync(cancellationToken);
        await EnsureActorCanGrantPermissionsAsync(actorUserId, requestedPermissionCodes, cancellationToken);

        if (request.Password is not null)
        {
            passwordPolicyValidator.Validate(request.Password);
        }

        if (!SignInMethods.KeepsAWayIn(new SignInMethodSnapshot(request.Password is not null, [])))
        {
            throw new WouldLeaveNoSignInMethodException(Guid.Empty)
            {
                Remedy = "Give the account a password. An identity link can be added afterwards.",
            };
        }

        var user = new User(Guid.NewGuid(), request.UserName, request.DisplayName, request.Email, ParseStatus(request.Status), false);
        dbContext.Users.Add(user);

        if (!string.IsNullOrWhiteSpace(request.Password))
        {
            dbContext.LocalCredentials.Add(new LocalCredential(user.Id, passwordHasher.HashPassword(request.Password), false, false, systemClock.UtcNow, systemClock.UtcNow));
        }

        foreach (var roleId in roleIds)
        {
            user.AssignRole(roleId, systemClock.UtcNow);
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.users.created", UsersAuditCategory, $"User '{user.UserName}' created.", new { user.Id, user.UserName, RoleIds = roleIds }));
        await dbContext.SaveChangesAsync(cancellationToken);

        return await LoadUserAsync(user.Id, cancellationToken);
    }

    public async Task<AdminUserResponse> UpdateUserAsync(Guid actorUserId, Guid userId, UpdateAdminUserRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Editing a user is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        if (request.Password is not null)
        {
            SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        }

        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role)
            .Include(entity => entity.ExternalIdentityLinks)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken)
            ?? throw new UserNotFoundException(userId);

        var newStatus = ParseStatus(request.Status);
        var wasActive = user.Status == UserStatus.Active;
        user.SetStatus(newStatus);

        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            ValidateEmailFormat(request.Email);
            await EnsureEmailUniqueAsync(request.Email, excludeUserId: userId, cancellationToken);
        }

        user.UpdateProfile(request.DisplayName, request.Email);

        if (wasActive && newStatus != UserStatus.Active)
        {
            await EnsureNotLastActiveAdministratorAsync(user, userId, cancellationToken);
        }

        if (request.Password is not null)
        {
            passwordPolicyValidator.Validate(request.Password);
        }

        var passwordChanged = !string.IsNullOrWhiteSpace(request.Password) && SetLocalPassword(user, request.Password);

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.users.updated", UsersAuditCategory, $"User '{user.UserName}' updated.", new { user.Id, user.DisplayName, Status = user.Status.ToString() }));
        if (newStatus != UserStatus.Active || passwordChanged)
        {
            await SaveAndEndSessionsAsync(userId, cancellationToken);
        }
        else
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return MapUser(user);
    }

    private async Task SaveAndEndSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await UserSessionRows.DeleteAsync(dbContext, userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await sessionStore.AnnounceUserSessionsEndedAsync(userId);
    }

    private async Task EnsureNotLastActiveAdministratorAsync(User user, Guid userId, CancellationToken cancellationToken)
    {
        var isAdmin = user.UserRoles.Any(ur => ur.Role.IsSystem);
        if (isAdmin)
        {
            var otherActiveAdminCount = await dbContext.UserRoles
                .Where(ur => ur.UserId != userId && ur.Role.IsSystem && ur.User.Status == UserStatus.Active)
                .Select(ur => ur.UserId)
                .Distinct()
                .CountAsync(cancellationToken);
            if (otherActiveAdminCount == 0)
            {
                throw new LastAdministratorException(userId);
            }
        }
    }

    private bool SetLocalPassword(User user, string password)
    {
        if (user.LocalCredential is null)
        {
            dbContext.LocalCredentials.Add(new LocalCredential(user.Id, passwordHasher.HashPassword(password), false, false, systemClock.UtcNow, systemClock.UtcNow));
        }
        else
        {
            user.LocalCredential.ChangePassword(passwordHasher.HashPassword(password), systemClock.UtcNow);
        }

        return true;
    }

    public async Task<IReadOnlyCollection<AdminRoleResponse>> GetRolesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RolesManage, cancellationToken);

        var roles = await dbContext.Roles
            .Include(entity => entity.RolePermissions)
                .ThenInclude(entity => entity.Permission)
            .OrderBy(entity => entity.Name)
            .ToListAsync(cancellationToken);

        return roles.Select(MapRole).ToArray();
    }

    public async Task<AdminRoleResponse> CreateRoleAsync(Guid actorUserId, CreateAdminRoleRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Creating a role is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RolesManage, cancellationToken);

        var normalizedName = request.Name.Trim().ToUpperInvariant();
        if (await dbContext.Roles.AnyAsync(entity => entity.NormalizedName == normalizedName, cancellationToken))
        {
            throw new ArgumentException(RoleNameTakenMessage, nameof(request));
        }

        var permissions = await LoadPermissionsAsync(request.PermissionCodes, cancellationToken);
        await EnsureActorCanGrantPermissionsAsync(actorUserId, permissions.Select(entity => entity.Code), cancellationToken);
        var role = new Role(Guid.NewGuid(), request.Name, request.Description, false);
        dbContext.Roles.Add(role);
        foreach (var permission in permissions)
        {
            dbContext.RolePermissions.Add(new RolePermission(role.Id, permission.Id));
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.roles.created", "roles", $"Role '{role.Name}' created.", new { role.Id, PermissionCodes = permissions.Select(entity => entity.Code).ToArray() }));
        await dbContext.SaveChangesAsync(cancellationToken);

        return await LoadRoleAsync(role.Id, cancellationToken);
    }

    public async Task<AdminRoleResponse> UpdateRoleAsync(Guid actorUserId, Guid roleId, UpdateAdminRoleRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Editing a role is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RolesManage, cancellationToken);

        var role = await dbContext.Roles
            .Include(entity => entity.RolePermissions)
            .SingleOrDefaultAsync(entity => entity.Id == roleId, cancellationToken)
            ?? throw new RoleNotFoundException(roleId);
        if (role.IsSystem)
        {
            throw new RoleMutationNotAllowedException(roleId);
        }

        var heldCodes = await dbContext.RolePermissions
            .Where(entity => entity.RoleId == roleId)
            .Select(entity => entity.Permission.Code)
            .ToListAsync(cancellationToken);
        await EnsureActorCanGrantPermissionsAsync(
            actorUserId, heldCodes, cancellationToken, "You cannot edit a role that holds permissions you cannot grant");

        var permissions = await LoadPermissionsAsync(request.PermissionCodes, cancellationToken);
        role.UpdateDefinition(request.Name, request.Description);

        var existingPermissionIds = role.RolePermissions.Select(entity => entity.PermissionId).ToHashSet();
        var requestedPermissionIds = permissions.Select(entity => entity.Id).ToHashSet();
        await EnsureActorCanGrantPermissionsAsync(
            actorUserId,
            permissions.Where(entity => !existingPermissionIds.Contains(entity.Id)).Select(entity => entity.Code),
            cancellationToken);
        var toRemove = role.RolePermissions.Where(entity => !requestedPermissionIds.Contains(entity.PermissionId)).ToArray();
        dbContext.RolePermissions.RemoveRange(toRemove);
        foreach (var permission in permissions.Where(entity => !existingPermissionIds.Contains(entity.Id)))
        {
            dbContext.RolePermissions.Add(new RolePermission(role.Id, permission.Id));
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.roles.updated", "roles", $"Role '{role.Name}' updated.", new { role.Id, PermissionCodes = permissions.Select(entity => entity.Code).ToArray() }));
        var permissionsChanged = toRemove.Length > 0
            || permissions.Any(entity => !existingPermissionIds.Contains(entity.Id));
        foreach (var signedOutUserId in await SaveRoleAsync(roleId, permissionsChanged, cancellationToken))
        {
            await sessionStore.AnnounceUserSessionsEndedAsync(signedOutUserId);
        }

        return await LoadRoleAsync(role.Id, cancellationToken);
    }

    private async Task<IReadOnlyList<Guid>> SaveRoleAsync(Guid roleId, bool endsMemberSessions, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: "IX_roles_NormalizedName" })
        {
            throw new DuplicateResourceException(RoleNameTakenMessage, exception);
        }

        IReadOnlyList<Guid> signedOut = [];
        if (endsMemberSessions)
        {
            signedOut = await dbContext.UserRoles
                .Where(ur => ur.RoleId == roleId)
                .Select(ur => ur.UserId)
                .Distinct()
                .ToListAsync(cancellationToken);
            await UserSessionRows.DeleteOfMembersAsync(dbContext, roleId, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return signedOut;
    }

    public async Task DeleteUserAsync(Guid actorUserId, Guid userId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Deleting a user is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (actorUserId == userId)
        {
            throw new CannotDeleteSelfException(userId);
        }

        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role)
            .Include(entity => entity.ExternalIdentityLinks)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken)
            ?? throw new UserNotFoundException(userId);

        var isAdmin = user.UserRoles.Any(ur => ur.Role.IsSystem);
        if (isAdmin)
        {
            var otherAdminCount = await dbContext.UserRoles
                .Where(ur => ur.UserId != userId && ur.Role.IsSystem && ur.User.Status == UserStatus.Active)
                .Select(ur => ur.UserId)
                .Distinct()
                .CountAsync(cancellationToken);
            if (otherAdminCount == 0)
            {
                throw new LastAdministratorException(userId);
            }
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await EnsureUserOwnsNoSharedResourcesAsync(userId, cancellationToken);
        var deletedFolderCount = await DeleteAutomationFoldersOfAsync(userId, cancellationToken);
        await presenceDevices.RemoveInTransactionAsync(userId, cancellationToken);

        var deviceAccessOverrides = await dbContext.DeviceAccessOverrides
            .Where(entity => entity.UserId == userId)
            .ToListAsync(cancellationToken);
        dbContext.DeviceAccessOverrides.RemoveRange(deviceAccessOverrides);

        var geofenceIds = await dbContext.Geofences
            .Where(entity => entity.UserId == userId)
            .Select(entity => entity.Id)
            .ToListAsync(cancellationToken);

        if (user.LocalCredential is not null)
        {
            dbContext.LocalCredentials.Remove(user.LocalCredential);
        }

        dbContext.ExternalIdentityLinks.RemoveRange(user.ExternalIdentityLinks);
        dbContext.UserRoles.RemoveRange(user.UserRoles);
        dbContext.Users.Remove(user);
        if (geofenceIds.Count > 0)
        {
            events.Raise(dbContext, new ObjectRemoved(HomeObjectKind.Geofence, geofenceIds));
        }


        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.users.deleted", UsersAuditCategory, $"User '{user.UserName}' deleted.", new { user.Id, user.UserName, DeletedAutomationFolderCount = deletedFolderCount }));

        await dbContext.UserGeofenceSignals
            .Where(row => row.UserId == userId || geofenceIds.Contains(row.GeofenceId))
            .ExecuteDeleteAsync(cancellationToken);
        await dbContext.Geofences
            .Where(entity => entity.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken))
        {
            await workflowDb.SaveChangesAsync(cancellationToken);
            await workflowScope.CommitAsync(cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await sessionStore.AnnounceUserSessionsEndedAsync(userId);
    }

    public async Task<AdminUserResponse> LinkExternalIdentityAsync(Guid actorUserId, Guid userId, LinkExternalIdentityRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Linking an external identity is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        var user = await LoadUserForAdminAsync(userId, cancellationToken);

        var oidc = await oidcSettings.ReadAsync(cancellationToken);
        var provider = oidc.Providers.SingleOrDefault(entity => entity.Id == request.ProviderId)
            ?? throw new OidcProviderNotFoundException();

        var subject = request.Subject.Trim();
        if (subject.Length == 0)
        {
            throw new ValidationException("An external identity subject is required.");
        }

        var conflicting = await dbContext.ExternalIdentityLinks
            .Include(entity => entity.User)
            .SingleOrDefaultAsync(entity => entity.Issuer == provider.Issuer && entity.Subject == subject, cancellationToken);
        if (conflicting is not null)
        {
            throw new DuplicateResourceException(conflicting.UserId == userId
                ? $"'{user.UserName}' is already linked to this {provider.Name} identity."
                : $"This {provider.Name} identity is already linked to '{conflicting.User.UserName}'. Unlink it there first.");
        }

        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
            Guid.NewGuid(),
            userId,
            provider.Issuer,
            subject,
            provider.Name,
            systemClock.UtcNow));

        dbContext.AuditEntries.Add(CreateAudit(
            actorUserId,
            "auth.oidc.admin-linked",
            UsersAuditCategory,
            $"External identity linked to user '{user.UserName}'.",
            signInAudit.ExternalIdentity(new { targetUserId = userId, user.UserName, provider = provider.Name, provider.Issuer, subject })));

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            dbContext.ChangeTracker.Clear();
            throw new DuplicateResourceException($"This {provider.Name} identity is already linked to an account.");
        }

        return MapUser(await LoadUserForAdminAsync(userId, cancellationToken));
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is Npgsql.PostgresException { SqlState: "23505" };
    }

    public async Task<AdminUserResponse> UnlinkExternalIdentityAsync(Guid actorUserId, Guid userId, Guid linkId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Unlinking an external identity is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        var user = await LoadUserForAdminAsync(userId, cancellationToken);

        var link = user.ExternalIdentityLinks.SingleOrDefault(entity => entity.Id == linkId)
            ?? throw new ExternalIdentityLinkNotFoundException(linkId);

        var before = await signInMethodReader.ReadAsync(userId, cancellationToken);
        var afterUnlink = before with
        {
            Providers = [.. before.Providers.Where(provider => provider.LinkId != linkId)],
        };

        if (SignInMethods.KeepsAWayIn(before) && !SignInMethods.KeepsAWayIn(afterUnlink))
        {
            throw new WouldLeaveNoSignInMethodException(userId);
        }

        dbContext.ExternalIdentityLinks.Remove(link);

        dbContext.AuditEntries.Add(CreateAudit(
            actorUserId,
            "auth.oidc.admin-unlinked",
            UsersAuditCategory,
            $"External identity unlinked from user '{user.UserName}'.",
            signInAudit.ExternalIdentity(new
            {
                targetUserId = userId,
                user.UserName,
                provider = link.ProviderName,
                link.Issuer,
                link.Subject,
                leftWithoutSignInMethod = !SignInMethods.KeepsAWayIn(afterUnlink),
            })));

        await SaveAndEndSessionsAsync(userId, cancellationToken);

        return MapUser(await LoadUserForAdminAsync(userId, cancellationToken));
    }

    public async Task<AdminSignInMethodsResponse> GetSignInMethodsAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var snapshot = await signInMethodReader.ReadAsync(userId, cancellationToken);

        var usableLinks = snapshot.Providers
            .Select(provider => new UsableSignInLinkResponse(provider.LinkId, provider.ProviderName))
            .ToArray();

        return new AdminSignInMethodsResponse(snapshot.HasPassword, usableLinks);
    }

    private async Task<User> LoadUserForAdminAsync(Guid userId, CancellationToken cancellationToken)
    {
        return await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role)
            .Include(entity => entity.ExternalIdentityLinks)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken)
            ?? throw new UserNotFoundException(userId);
    }

    public async Task DeleteRoleAsync(Guid actorUserId, Guid roleId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Deleting a role is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RolesManage, cancellationToken);

        var role = await dbContext.Roles
            .Include(entity => entity.RolePermissions)
            .Include(entity => entity.UserRoles)
            .SingleOrDefaultAsync(entity => entity.Id == roleId, cancellationToken)
            ?? throw new RoleNotFoundException(roleId);

        if (role.IsSystem)
        {
            throw new DeleteRoleNotAllowedException(roleId);
        }

        var assignedUserCount = role.UserRoles.Count;
        if (assignedUserCount > 0)
        {
            throw new RoleInUseException(roleId, assignedUserCount);
        }

        dbContext.RolePermissions.RemoveRange(role.RolePermissions);
        dbContext.Roles.Remove(role);

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.roles.deleted", "roles", $"Role '{role.Name}' deleted.", new { role.Id, role.Name }));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<PermissionResponse>> GetPermissionsAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.PermissionsView, cancellationToken);

        return await dbContext.Permissions
            .OrderBy(entity => entity.Code)
            .Select(entity => new PermissionResponse(entity.Id, entity.Code, entity.DisplayName, entity.Description, entity.IsSystem))
            .ToListAsync(cancellationToken);
    }

    public async Task<AdminUserResponse> UpdateUserRolesAsync(Guid actorUserId, Guid userId, UpdateUserRolesRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Assigning roles to a user is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RolesManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        var user = await dbContext.Users
            .Include(entity => entity.UserRoles)
            .Include(entity => entity.ExternalIdentityLinks)
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken)
            ?? throw new UserNotFoundException(userId);

        var roleIds = request.RoleIds.Distinct().ToArray();
        var roles = await dbContext.Roles.Where(entity => roleIds.Contains(entity.Id)).ToListAsync(cancellationToken);
        if (roles.Count != roleIds.Length)
        {
            throw new ArgumentException("One or more roles do not exist.", nameof(request));
        }

        var currentUserRoleIds = user.UserRoles.Select(ur => ur.RoleId).ToHashSet();
        user.ReplaceRoles(roleIds, systemClock.UtcNow);

        var currentlyHasAdminRole = await dbContext.Roles
            .AnyAsync(r => currentUserRoleIds.Contains(r.Id) && r.IsSystem, cancellationToken);
        var willHaveAdminRole = roles.Any(r => r.IsSystem);

        if (currentlyHasAdminRole && !willHaveAdminRole)
        {
            var otherAdminCount = await dbContext.UserRoles
                .Where(ur => ur.UserId != userId && ur.Role.IsSystem && ur.User.Status == UserStatus.Active)
                .Select(ur => ur.UserId)
                .Distinct()
                .CountAsync(cancellationToken);
            if (otherAdminCount == 0)
            {
                throw new LastAdministratorException(userId);
            }
        }

        var newlyGrantedRoleIds = roleIds.Where(id => !currentUserRoleIds.Contains(id)).ToArray();
        if (newlyGrantedRoleIds.Length > 0)
        {
            var grantedPermissionCodes = await dbContext.RolePermissions
                .Where(rp => newlyGrantedRoleIds.Contains(rp.RoleId))
                .Join(dbContext.Permissions, rp => rp.PermissionId, p => p.Id, (rp, p) => p.Code)
                .Distinct()
                .ToListAsync(cancellationToken);
            await EnsureActorCanGrantPermissionsAsync(actorUserId, grantedPermissionCodes, cancellationToken);
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.user_roles.updated", UsersAuditCategory, $"Roles for '{user.UserName}' updated.", new { user.Id, RoleIds = roleIds }));
        await SaveAndEndSessionsAsync(userId, cancellationToken);

        return await LoadUserAsync(user.Id, cancellationToken);
    }

    public async Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var permissionCodes = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        var overrides = await dbContext.DeviceAccessOverrides
            .Where(entity => entity.UserId == userId)
            .ToDictionaryAsync(entity => entity.LogicalDeviceId, entity => entity.Mode, cancellationToken);
        var timeWindowsByDevice = (await dbContext.DeviceAccessTimeWindows
            .Where(entity => entity.UserId == userId)
            .ToListAsync(cancellationToken))
            .GroupBy(entity => entity.LogicalDeviceId)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<DeviceAccessTimeWindow>)g.ToArray());
        var devices = await dbContext.LogicalDevices
            .Include(entity => entity.Room)
            .OrderBy(entity => entity.FriendlyName)
            .ToListAsync(cancellationToken);
        var othersPresenceDevices = (await dbContext.UserPresenceDevices.AsNoTracking()
            .Where(entity => entity.UserId != userId)
            .Select(entity => entity.LogicalDeviceId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var homeLocalNow = timeWindowsByDevice.Count > 0 ? LoadHomeLocalMoment() : null;
        return devices
            .Select(device =>
            {
                DeviceAccessOverrideMode? mode = overrides.TryGetValue(device.Id, out var overrideMode) ? overrideMode : null;
                var windows = timeWindowsByDevice.TryGetValue(device.Id, out var tw) ? tw : [];
                var windowTuples = windows.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime));
                var isTimeRestricted = windows.Count > 0;
                var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windowTuples, homeLocalNow);
                var access = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
                    permissionCodes, mode, isWithinWindow, isTimeRestricted, othersPresenceDevices.Contains(device.Id));
                var timeWindowResponses = windows
                    .OrderBy(w => w.DayOfWeek)
                    .ThenBy(w => w.StartTime)
                    .Select(MapTimeWindow)
                    .ToArray();
                return new UserDeviceAccessResponse(device.Id, device.FriendlyName, device.Room?.Name, mode?.ToString(), access.CanView, access.CanControl, access.ResolutionSource.ToString(), timeWindowResponses);
            })
            .ToArray();
    }

    public async Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid actorUserId, Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Changing a device access grant is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var device = await dbContext.LogicalDevices
            .Include(entity => entity.Room)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);

        var existing = await dbContext.DeviceAccessOverrides.SingleOrDefaultAsync(entity => entity.UserId == userId && entity.LogicalDeviceId == deviceId, cancellationToken);
        DeviceAccessOverrideMode? mode = null;
        if (!string.IsNullOrWhiteSpace(request.Mode))
        {
            mode = Enum.Parse<DeviceAccessOverrideMode>(request.Mode, true);
        }

        if (mode is null)
        {
            if (existing is not null)
            {
                dbContext.DeviceAccessOverrides.Remove(existing);
            }
        }
        else if (existing is null)
        {
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, mode.Value, systemClock.UtcNow));
        }
        else
        {
            existing.SetMode(mode.Value, systemClock.UtcNow);
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.device_access.updated", UsersAuditCategory, $"Device access for user '{userId}' updated.", new { UserId = userId, LogicalDeviceId = deviceId, Mode = mode?.ToString() }));
        await dbContext.SaveChangesAsync(cancellationToken);
        await EndCameraViewingAsync(userId, device.DeviceType);

        var permissionCodes = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        var existingWindows = await dbContext.DeviceAccessTimeWindows
            .Where(w => w.UserId == userId && w.LogicalDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        var windowTuples = existingWindows.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime));
        var isTimeRestricted = existingWindows.Count > 0;
        var homeLocalNow = isTimeRestricted ? LoadHomeLocalMoment() : null;
        var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windowTuples, homeLocalNow);
        var isAnotherMembersPresence = await dbContext.UserPresenceDevices.AsNoTracking()
            .AnyAsync(entity => entity.LogicalDeviceId == deviceId && entity.UserId != userId, cancellationToken);
        var access = AuthorizationPolicyEvaluator.ResolveDeviceAccess(
            permissionCodes, mode, isWithinWindow, isTimeRestricted, isAnotherMembersPresence);
        var timeWindowResponses = existingWindows
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(MapTimeWindow)
            .ToArray();
        return new UserDeviceAccessResponse(device.Id, device.FriendlyName, device.Room?.Name, mode?.ToString(), access.CanView, access.CanControl, access.ResolutionSource.ToString(), timeWindowResponses);
    }

    public async Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> GetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        if (!await dbContext.LogicalDevices.AnyAsync(entity => entity.Id == deviceId, cancellationToken))
        {
            throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);
        }

        return await dbContext.DeviceAccessTimeWindows
            .Where(w => w.UserId == userId && w.LogicalDeviceId == deviceId)
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(w => MapTimeWindow(w))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> SetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, SetDeviceAccessTimeWindowsRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Changing device access time windows is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var deviceType = await dbContext.LogicalDevices
            .Where(entity => entity.Id == deviceId)
            .Select(entity => entity.DeviceType)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);

        var existing = await dbContext.DeviceAccessTimeWindows
            .Where(w => w.UserId == userId && w.LogicalDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        dbContext.DeviceAccessTimeWindows.RemoveRange(existing);

        var newWindows = request.TimeWindows
            .Select(req => new DeviceAccessTimeWindow(
                Guid.NewGuid(),
                userId,
                deviceId,
                Enum.Parse<DayOfWeek>(req.DayOfWeek, true),
                TimeOnly.Parse(req.StartTime, CultureInfo.InvariantCulture),
                TimeOnly.Parse(req.EndTime, CultureInfo.InvariantCulture)))
            .ToArray();

        dbContext.DeviceAccessTimeWindows.AddRange(newWindows);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.device_access_time_windows.updated", UsersAuditCategory, $"Time windows for user '{userId}' device '{deviceId}' updated.", new { UserId = userId, LogicalDeviceId = deviceId, Count = newWindows.Length }));
        await dbContext.SaveChangesAsync(cancellationToken);
        await EndCameraViewingAsync(userId, deviceType);

        return newWindows
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(MapTimeWindow)
            .ToArray();
    }

    private Task EndCameraViewingAsync(Guid userId, string deviceType) =>
        Enum.TryParse<Reeve.Contracts.Devices.Canonical.DeviceType>(deviceType, ignoreCase: true, out var type)
        && type == Reeve.Contracts.Devices.Canonical.DeviceType.Camera
            ? hubCredentialRevocations.RevokeUserAsync(userId)
            : Task.CompletedTask;

    public async Task<IReadOnlyCollection<UserSceneAccessResponse>> GetUserSceneAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var permissionCodes = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        var overrides = await dbContext.SceneAccessOverrides
            .Where(entity => entity.UserId == userId)
            .ToDictionaryAsync(entity => entity.SceneId, entity => entity.Mode, cancellationToken);
        var timeWindowsByScene = (await dbContext.SceneAccessTimeWindows
            .Where(entity => entity.UserId == userId)
            .ToListAsync(cancellationToken))
            .GroupBy(entity => entity.SceneId)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<SceneAccessTimeWindow>)g.ToArray());
        var scenes = await dbContext.Scenes
            .OrderBy(entity => entity.Name)
            .ToListAsync(cancellationToken);

        var homeLocalNow = timeWindowsByScene.Count > 0 ? LoadHomeLocalMoment() : null;
        return scenes
            .Select(scene =>
            {
                SceneAccessOverrideMode? mode = overrides.TryGetValue(scene.Id, out var overrideMode) ? overrideMode : null;
                var windows = timeWindowsByScene.TryGetValue(scene.Id, out var tw) ? tw : [];
                var windowTuples = windows.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime));
                var isTimeRestricted = windows.Count > 0;
                var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windowTuples, homeLocalNow);
                var access = AuthorizationPolicyEvaluator.ResolveSceneAccess(permissionCodes, mode, isWithinWindow, isTimeRestricted);
                var timeWindowResponses = windows
                    .OrderBy(w => w.DayOfWeek)
                    .ThenBy(w => w.StartTime)
                    .Select(MapSceneTimeWindow)
                    .ToArray();
                return new UserSceneAccessResponse(scene.Id, scene.Name, scene.IsEnabled, mode?.ToString(), access.CanAccess, access.ResolutionSource.ToString(), timeWindowResponses);
            })
            .ToArray();
    }

    public async Task<UserSceneAccessResponse> UpdateUserSceneAccessAsync(Guid actorUserId, Guid userId, Guid sceneId, UpdateUserSceneAccessRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Changing a scene access grant is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        var scene = await dbContext.Scenes
            .SingleOrDefaultAsync(entity => entity.Id == sceneId, cancellationToken)
            ?? throw new Reeve.Application.Scenes.SceneNotFoundException(sceneId);

        var existing = await dbContext.SceneAccessOverrides.SingleOrDefaultAsync(entity => entity.UserId == userId && entity.SceneId == sceneId, cancellationToken);
        SceneAccessOverrideMode? mode = null;
        if (!string.IsNullOrWhiteSpace(request.Mode))
        {
            mode = Enum.Parse<SceneAccessOverrideMode>(request.Mode, true);
        }

        if (mode is null)
        {
            if (existing is not null)
            {
                dbContext.SceneAccessOverrides.Remove(existing);
            }
        }
        else if (existing is null)
        {
            dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(userId, sceneId, mode.Value, systemClock.UtcNow));
        }
        else
        {
            existing.SetMode(mode.Value, systemClock.UtcNow);
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.scene_access.updated", UsersAuditCategory, $"Scene access for user '{userId}' updated.", new { UserId = userId, SceneId = sceneId, Mode = mode?.ToString() }));
        await dbContext.SaveChangesAsync(cancellationToken);

        var permissionCodes = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        var existingWindows = await dbContext.SceneAccessTimeWindows
            .Where(w => w.UserId == userId && w.SceneId == sceneId)
            .ToListAsync(cancellationToken);
        var windowTuples = existingWindows.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime));
        var isTimeRestricted = existingWindows.Count > 0;
        var homeLocalNow = isTimeRestricted ? LoadHomeLocalMoment() : null;
        var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windowTuples, homeLocalNow);
        var access = AuthorizationPolicyEvaluator.ResolveSceneAccess(permissionCodes, mode, isWithinWindow, isTimeRestricted);
        var timeWindowResponses = existingWindows
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(MapSceneTimeWindow)
            .ToArray();
        return new UserSceneAccessResponse(scene.Id, scene.Name, scene.IsEnabled, mode?.ToString(), access.CanAccess, access.ResolutionSource.ToString(), timeWindowResponses);
    }

    public async Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> GetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        if (!await dbContext.Scenes.AnyAsync(entity => entity.Id == sceneId, cancellationToken))
        {
            throw new Reeve.Application.Scenes.SceneNotFoundException(sceneId);
        }

        return await dbContext.SceneAccessTimeWindows
            .Where(w => w.UserId == userId && w.SceneId == sceneId)
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(w => MapSceneTimeWindow(w))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> SetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, SetSceneAccessTimeWindowsRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Changing scene access time windows is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
        SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
        await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);

        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new UserNotFoundException(userId);
        }

        if (!await dbContext.Scenes.AnyAsync(entity => entity.Id == sceneId, cancellationToken))
        {
            throw new Reeve.Application.Scenes.SceneNotFoundException(sceneId);
        }

        var existing = await dbContext.SceneAccessTimeWindows
            .Where(w => w.UserId == userId && w.SceneId == sceneId)
            .ToListAsync(cancellationToken);
        dbContext.SceneAccessTimeWindows.RemoveRange(existing);

        var newWindows = request.TimeWindows
            .Select(req => new SceneAccessTimeWindow(
                Guid.NewGuid(),
                userId,
                sceneId,
                Enum.Parse<DayOfWeek>(req.DayOfWeek, true),
                TimeOnly.Parse(req.StartTime, CultureInfo.InvariantCulture),
                TimeOnly.Parse(req.EndTime, CultureInfo.InvariantCulture)))
            .ToArray();

        dbContext.SceneAccessTimeWindows.AddRange(newWindows);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "admin.scene_access_time_windows.updated", UsersAuditCategory, $"Time windows for user '{userId}' scene '{sceneId}' updated.", new { UserId = userId, SceneId = sceneId, Count = newWindows.Length }));
        await dbContext.SaveChangesAsync(cancellationToken);

        return newWindows
            .OrderBy(w => w.DayOfWeek)
            .ThenBy(w => w.StartTime)
            .Select(MapSceneTimeWindow)
            .ToArray();
    }

    public async Task<PaginatedAuditEntriesResponse> GetAuditEntriesAsync(Guid actorUserId, AuditLogFilter filter, PaginationOptions pagination, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.AuditView, cancellationToken);

        var query = dbContext.AuditEntries.AsNoTracking();
        query = ApplyAuditFilter(query, filter);

        var totalCount = await query.CountAsync(cancellationToken);

        var (page, pageSize) = Paging.ClampPage(pagination.Page, pagination.PageSize, 1000);

        var rows = await query
            .OrderByDescending(entity => entity.CreatedAtUtc)
            .ApplyPage(page, pageSize, 1000)
            .ToListAsync(cancellationToken);

        var names = await LoadAuditUserNamesAsync(rows.Select(r => r.UserId), new Dictionary<Guid, string>(), cancellationToken);
        var entries = rows
            .Select(r => new AuditEntryResponse(
                r.Id, r.UserId, r.EventType, r.Scope, r.Description, r.MetadataJson, r.CreatedAtUtc,
                r.UserId is { } id && names.TryGetValue(id, out var name) ? name : null))
            .ToList();

        return new PaginatedAuditEntriesResponse(entries, page, pageSize, totalCount);
    }

    public async Task<AuditFacetsResponse> GetAuditFacetsAsync(Guid actorUserId, AuditFacetsFilter filter, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.AuditView, cancellationToken);

        const int cap = 1000;
        var query = ApplyAuditFilter(dbContext.AuditEntries.AsNoTracking(), new AuditLogFilter(filter.FromUtc, filter.ToUtc));

        var eventTypes = await query.Select(e => e.EventType).Distinct().OrderBy(v => v).Take(cap).ToListAsync(cancellationToken);
        var scopes = await query.Select(e => e.Scope).Distinct().OrderBy(v => v).Take(cap).ToListAsync(cancellationToken);
        var actorIds = await query.Where(e => e.UserId != null).Select(e => e.UserId!.Value).Distinct().OrderBy(id => id).Take(cap).ToListAsync(cancellationToken);

        var names = await LoadAuditUserNamesAsync(actorIds.Select(id => (Guid?)id), new Dictionary<Guid, string>(), cancellationToken);
        var actors = actorIds
            .Select(id => new AuditActorFacet(id, names.TryGetValue(id, out var name) ? name : null))
            .OrderBy(a => a.DisplayName ?? a.Id.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AuditFacetsResponse(eventTypes, scopes, actors);
    }

    private async Task<Dictionary<Guid, string>> LoadAuditUserNamesAsync(
        IEnumerable<Guid?> userIds, Dictionary<Guid, string> known, CancellationToken cancellationToken)
    {
        var missing = userIds.Where(id => id.HasValue).Select(id => id!.Value).Where(id => !known.ContainsKey(id)).Distinct().ToList();
        if (missing.Count == 0)
            return known;

        var users = await dbContext.Users
            .AsNoTracking()
            .Where(u => missing.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.UserName })
            .ToListAsync(cancellationToken);
        foreach (var user in users)
            known[user.Id] = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
        return known;
    }

    public async Task ExportAuditEntriesAsCsvAsync(Guid actorUserId, AuditLogFilter filter, Stream outputStream, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.AuditView, cancellationToken);

        await using var writer = new StreamWriter(outputStream, leaveOpen: true);

        await writer.WriteLineAsync("Id,UserId,EventType,Scope,Description,Metadata,CreatedAtUtc,UserDisplayName".AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);

        var query = dbContext.AuditEntries.AsNoTracking();
        query = ApplyAuditFilter(query, filter);

        const int pageSize = 1000;
        var totalWritten = 0;
        const int maxRecords = 100000;
        DateTimeOffset? lastCreatedAtUtc = null;
        Guid? lastId = null;
        var names = new Dictionary<Guid, string>();

        while (totalWritten < maxRecords)
        {
            var pageQuery = ApplyAuditCursor(query, lastCreatedAtUtc, lastId);

            var entries = await pageQuery
                .Take(pageSize + 1)
                .Select(entity => new { entity.Id, entity.UserId, entity.EventType, entity.Scope, entity.Description, entity.MetadataJson, entity.CreatedAtUtc })
                .ToListAsync(cancellationToken);

            if (entries.Count == 0)
            {
                break;
            }

            await LoadAuditUserNamesAsync(entries.Take(pageSize).Select(e => e.UserId), names, cancellationToken);

            foreach (var entry in entries.Take(pageSize))
            {
                var userName = entry.UserId is { } id && names.TryGetValue(id, out var name) ? name : null;
                var line = FormatCsvLine(entry.Id.ToString(), entry.UserId?.ToString(), entry.EventType, entry.Scope, entry.Description, entry.MetadataJson, entry.CreatedAtUtc.ToString("O"), userName);
                await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
                totalWritten++;
            }

            await writer.FlushAsync(cancellationToken);

            if (entries.Count <= pageSize)
            {
                break;
            }

            var lastEntry = entries[pageSize - 1];
            lastCreatedAtUtc = lastEntry.CreatedAtUtc;
            lastId = lastEntry.Id;
        }

        await writer.FlushAsync(cancellationToken);
    }

    private static IQueryable<AuditEntry> ApplyAuditCursor(IQueryable<AuditEntry> query, DateTimeOffset? lastCreatedAtUtc, Guid? lastId)
    {
        IQueryable<AuditEntry> pageQuery = query.OrderByDescending(entity => entity.CreatedAtUtc).ThenByDescending(entity => entity.Id);

        if (lastCreatedAtUtc.HasValue && lastId.HasValue)
        {
            pageQuery = pageQuery.Where(entity => entity.CreatedAtUtc < lastCreatedAtUtc || (entity.CreatedAtUtc == lastCreatedAtUtc && entity.Id < lastId));
        }

        return pageQuery;
    }

    private static IQueryable<AuditEntry> ApplyAuditFilter(IQueryable<AuditEntry> query, AuditLogFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.EventType))
        {
            query = query.Where(e => e.EventType == filter.EventType);
        }

        if (!string.IsNullOrWhiteSpace(filter.Scope))
        {
            query = query.Where(e => e.Scope == filter.Scope);
        }

        if (filter.ActorUserId.HasValue)
        {
            query = query.Where(e => e.UserId == filter.ActorUserId.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.ActionPrefix))
        {
            query = query.Where(e => e.EventType.StartsWith(filter.ActionPrefix));
        }

        if (filter.FromUtc.HasValue)
        {
            query = query.Where(e => e.CreatedAtUtc >= filter.FromUtc.Value);
        }

        if (filter.ToUtc.HasValue)
        {
            query = query.Where(e => e.CreatedAtUtc <= filter.ToUtc.Value);
        }

        return query;
    }

    private static string FormatCsvLine(params string?[] fields)
        => string.Join(",", fields.Select(CsvField.Neutralize));

    private async Task<AdminUserResponse> LoadUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role)
            .Include(entity => entity.ExternalIdentityLinks)
            .SingleAsync(entity => entity.Id == userId, cancellationToken);

        return MapUser(user);
    }

    private async Task<AdminRoleResponse> LoadRoleAsync(Guid roleId, CancellationToken cancellationToken)
    {
        var role = await dbContext.Roles
            .Include(entity => entity.RolePermissions)
                .ThenInclude(entity => entity.Permission)
            .SingleAsync(entity => entity.Id == roleId, cancellationToken);

        return MapRole(role);
    }

    private async Task<IReadOnlyCollection<Permission>> LoadPermissionsAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken)
    {
        var normalizedCodes = permissionCodes.Select(code => code.Trim().ToLowerInvariant()).Distinct().ToArray();
        var permissions = await dbContext.Permissions.Where(entity => normalizedCodes.Contains(entity.Code)).ToListAsync(cancellationToken);
        if (permissions.Count != normalizedCodes.Length)
        {
            throw new ArgumentException("One or more permissions do not exist.", nameof(permissionCodes));
        }

        return permissions;
    }

    private async Task EnsureActorCanGrantPermissionsAsync(
        Guid actorUserId,
        IEnumerable<string> permissionCodes,
        CancellationToken cancellationToken,
        string refusal = "You cannot grant permissions you do not hold")
    {
        var requested = permissionCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (requested.Length == 0)
        {
            return;
        }

        var grantable = await authorizationService.GetGrantablePermissionCodesAsync(actorUserId, cancellationToken);
        if (grantable is null)
        {
            return;
        }

        var disallowed = requested
            .Where(code => !grantable.Contains(code))
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();
        if (disallowed.Length > 0)
        {
            throw new RoleEscalationNotAllowedException(
                $"{refusal}: {string.Join(", ", disallowed)}.");
        }
    }

    private static AdminUserResponse MapUser(User user)
    {
        var orderedRoles = user.UserRoles.Select(entity => entity.Role).OrderBy(entity => entity.Name).ToArray();
        return new AdminUserResponse(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.Email,
            user.Status.ToString(),
            user.IsBuiltInAdministrator,
            user.LocalCredential is not null,
            orderedRoles.Select(entity => entity.Id).ToArray(),
            orderedRoles.Select(entity => entity.Name).ToArray(),
            user.ExternalIdentityLinks.OrderBy(entity => entity.LinkedAtUtc).Select(entity => new ExternalIdentityLinkResponse(entity.Id, entity.Issuer, entity.Subject, entity.ProviderName, entity.LinkedAtUtc)).ToArray());
    }

    private static AdminRoleResponse MapRole(Role role)
    {
        return new AdminRoleResponse(
            role.Id,
            role.Name,
            role.Description,
            role.IsSystem,
            role.RolePermissions.Select(entity => entity.Permission.Code).OrderBy(code => code).ToArray());
    }

    private static UserStatus ParseStatus(string value)
    {
        return Enum.Parse<UserStatus>(value, true);
    }

    private static DeviceAccessTimeWindowResponse MapTimeWindow(DeviceAccessTimeWindow window)
    {
        return new DeviceAccessTimeWindowResponse(
            window.Id,
            window.DayOfWeek.ToString(),
            window.StartTime.ToString(TimeWindowFormat),
            window.EndTime.ToString(TimeWindowFormat));
    }

    private static SceneAccessTimeWindowResponse MapSceneTimeWindow(SceneAccessTimeWindow window)
    {
        return new SceneAccessTimeWindowResponse(
            window.Id,
            window.DayOfWeek.ToString(),
            window.StartTime.ToString(TimeWindowFormat),
            window.EndTime.ToString(TimeWindowFormat));
    }

    private HomeLocalMoment? LoadHomeLocalMoment() =>
        HouseholdTimeZone.LocalMomentAt(systemClock.UtcNow, (homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home))).TimeZoneId, logger);

    private AuditEntry CreateAudit(Guid actorUserId, string eventType, string scope, string description, object metadata)
    {
        return new AuditEntry(Guid.NewGuid(), actorUserId, eventType, scope, description, JsonSerializer.Serialize(metadata), systemClock.UtcNow);
    }

    private static void ValidateEmailFormat(string email)
    {
        var attr = new EmailAddressAttribute();
        if (!attr.IsValid(email))
        {
            throw new InvalidEmailFormatException(email);
        }

        try
        {
            var mailAddress = new MailAddress(email);
            var host = mailAddress.Host;
            if (!host.Contains('.', StringComparison.Ordinal))
            {
                throw new InvalidEmailFormatException(email);
            }
        }
        catch (FormatException)
        {
            throw new InvalidEmailFormatException(email);
        }
    }

    private async Task EnsureEmailUniqueAsync(string email, Guid? excludeUserId, CancellationToken cancellationToken)
    {
        var normalizedEmail = email.Trim().ToUpperInvariant();
        var query = dbContext.Users.Where(u => u.Email != null && u.Email.ToUpper() == normalizedEmail);
        if (excludeUserId.HasValue)
        {
            query = query.Where(u => u.Id != excludeUserId.Value);
        }
        if (await query.AnyAsync(cancellationToken))
        {
            throw new DuplicateEmailException(email);
        }
    }

    private async Task<int> DeleteAutomationFoldersOfAsync(Guid userId, CancellationToken cancellationToken)
    {
        var folderIds = await dbContext.AutomationFolders
            .Where(folder => folder.CreatedByUserId == userId)
            .Select(folder => folder.Id)
            .ToListAsync(cancellationToken);
        var folders = new AutomationFolderService(dbContext, workflowDb, workflowTransaction, systemClock);
        foreach (var folderId in folderIds)
        {
            await folders.DeleteFolderAsync(userId, folderId, cancellationToken);
        }

        return folderIds.Count;
    }

    private async Task EnsureUserOwnsNoSharedResourcesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var parts = new List<string>();

        var sceneCount = await dbContext.Scenes
            .Where(s => s.CreatedByUserId == userId)
            .CountAsync(cancellationToken);
        if (sceneCount > 0)
            parts.Add($"{sceneCount} scene(s)");

        var automationCount = await dbContext.Automations
            .Where(a => a.CreatedByUserId == userId)
            .CountAsync(cancellationToken);
        if (automationCount > 0)
            parts.Add($"{automationCount} automation(s)");

        var workflowCount = await workflowDb.Workflows
            .Where(w => w.CreatedByUserId == userId)
            .CountAsync(cancellationToken);
        if (workflowCount > 0)
            parts.Add($"{workflowCount} workflow(s)");

        var workflowVersionCount = await workflowDb.WorkflowVersions
            .Where(v => v.CreatedByUserId == userId)
            .CountAsync(cancellationToken);
        if (workflowVersionCount > 0 && workflowCount == 0)
            parts.Add($"{workflowVersionCount} workflow version(s)");

        var helperCount = await dbContext.Helpers
            .Where(h => h.CreatedByUserId == userId)
            .CountAsync(cancellationToken);
        if (helperCount > 0)
            parts.Add($"{helperCount} helper(s)");

        if (parts.Count > 0)
        {
            throw new UserOwnsResourcesException(userId, string.Join(", ", parts));
        }
    }
}
