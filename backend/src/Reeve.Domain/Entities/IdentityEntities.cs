namespace Reeve.Domain.Entities;

public enum UserStatus
{
    Pending = 0,
    Active = 1,
    Disabled = 2
}

public enum DeviceAccessOverrideMode
{
    Hidden = 0,
    ViewOnly = 1
}

public enum SceneAccessOverrideMode
{
    Hidden = 0
}

public sealed class User
{
    private readonly List<UserRole> userRoles = [];
    private readonly List<ExternalIdentityLink> externalIdentityLinks = [];

    private User()
    {
    }

    public User(Guid id, string userName, string displayName, string? email, UserStatus status, bool isBuiltInAdministrator)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(id)) : id;
        UserName = NormalizeRequired(userName, nameof(userName));
        NormalizedUserName = NormalizeUserName(userName);
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        Email = NormalizeOptional(email);
        Status = status;
        IsBuiltInAdministrator = isBuiltInAdministrator;
    }

    public Guid Id { get; private set; }

    public string UserName { get; private set; } = null!;

    public string NormalizedUserName { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string? Email { get; private set; }

    public UserStatus Status { get; private set; }

    public bool IsBuiltInAdministrator { get; private set; }

    public LocalCredential? LocalCredential { get; private set; }

    public DateTimeOffset? OnboardingCompletedAtUtc { get; private set; }

    public IReadOnlyCollection<UserRole> UserRoles => userRoles;

    public IReadOnlyCollection<ExternalIdentityLink> ExternalIdentityLinks => externalIdentityLinks;

    public void MarkOnboardingCompleted(DateTimeOffset completedAtUtc)
    {
        OnboardingCompletedAtUtc = completedAtUtc;
    }

    public void UpdateProfile(string displayName, string? email)
    {
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        Email = NormalizeOptional(email);
    }

    public void SetStatus(UserStatus status)
    {
        if (IsBuiltInAdministrator && status != UserStatus.Active && status != Status)
        {
            throw new BuiltInAdministratorProtectedException(Id, "The built-in administrator cannot be disabled. It is the administrator with a password that the deployment can admit when the identity provider is down.");
        }

        Status = status;
    }

    public void AssignRole(Guid roleId, DateTimeOffset assignedAtUtc)
    {
        if (userRoles.All(entity => entity.RoleId != roleId))
        {
            userRoles.Add(new UserRole(Id, roleId, assignedAtUtc));
        }
    }

    public void ReplaceRoles(IReadOnlyCollection<Guid> roleIds, DateTimeOffset assignedAtUtc)
    {
        if (IsBuiltInAdministrator && !roleIds.Contains(Role.AdministratorId))
        {
            throw new BuiltInAdministratorProtectedException(Id, "The built-in administrator cannot lose the Administrator role. It is the administrator with a password that the deployment can admit when the identity provider is down.");
        }

        userRoles.RemoveAll(entity => !roleIds.Contains(entity.RoleId));
        foreach (var roleId in roleIds)
        {
            AssignRole(roleId, assignedAtUtc);
        }
    }

    public static string NormalizeUserName(string userName)
    {
        return NormalizeRequired(userName, nameof(userName)).ToUpperInvariant();
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class LocalCredential
{
    private LocalCredential()
    {
    }

    public LocalCredential(Guid userId, string passwordHash, bool isBootstrapCredential, bool mustChangePassword, DateTimeOffset createdAtUtc, DateTimeOffset? passwordChangedAtUtc)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        PasswordHash = NormalizeRequired(passwordHash, nameof(passwordHash));
        IsBootstrapCredential = isBootstrapCredential;
        MustChangePassword = mustChangePassword;
        CreatedAtUtc = createdAtUtc;
        PasswordChangedAtUtc = passwordChangedAtUtc;
    }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public string PasswordHash { get; private set; } = null!;

    public bool IsBootstrapCredential { get; private set; }

    public bool MustChangePassword { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? PasswordChangedAtUtc { get; private set; }

    public void ChangePassword(string passwordHash, DateTimeOffset changedAtUtc)
    {
        PasswordHash = NormalizeRequired(passwordHash, nameof(passwordHash));
        MustChangePassword = false;
        IsBootstrapCredential = false;
        PasswordChangedAtUtc = changedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class BuiltInAdministratorProtectedException(Guid userId, string message) : DomainException(message)
{
    public Guid UserId { get; } = userId;
}

public sealed class Role
{
    public static readonly Guid AdministratorId = Guid.Parse("8742995c-9e00-43f2-80ca-df6777a4ccf7");

    private readonly List<RolePermission> rolePermissions = [];
    private readonly List<UserRole> userRoles = [];

    private Role()
    {
    }

    public Role(Guid id, string name, string description, bool isSystem)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Role id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        NormalizedName = Name.ToUpperInvariant();
        Description = NormalizeRequired(description, nameof(description));
        IsSystem = isSystem;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string NormalizedName { get; private set; } = null!;

    public string Description { get; private set; } = null!;

    public bool IsSystem { get; private set; }

    public IReadOnlyCollection<RolePermission> RolePermissions => rolePermissions;

    public IReadOnlyCollection<UserRole> UserRoles => userRoles;

    public void UpdateDefinition(string name, string description)
    {
        Name = NormalizeRequired(name, nameof(name));
        NormalizedName = Name.ToUpperInvariant();
        Description = NormalizeRequired(description, nameof(description));
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class Permission
{
    private readonly List<RolePermission> rolePermissions = [];

    private Permission()
    {
    }

    public Permission(Guid id, string code, string displayName, string description, bool isSystem)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Permission id is required.", nameof(id)) : id;
        Code = NormalizeRequired(code, nameof(code)).ToLowerInvariant();
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        Description = NormalizeRequired(description, nameof(description));
        IsSystem = isSystem;
    }

    public Guid Id { get; private set; }

    public string Code { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string Description { get; private set; } = null!;

    public bool IsSystem { get; private set; }

    public IReadOnlyCollection<RolePermission> RolePermissions => rolePermissions;

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class RolePermission
{
    private RolePermission()
    {
    }

    public RolePermission(Guid roleId, Guid permissionId)
    {
        RoleId = roleId == Guid.Empty ? throw new ArgumentException("Role id is required.", nameof(roleId)) : roleId;
        PermissionId = permissionId == Guid.Empty ? throw new ArgumentException("Permission id is required.", nameof(permissionId)) : permissionId;
    }

    public Guid RoleId { get; private set; }

    public Role Role { get; private set; } = null!;

    public Guid PermissionId { get; private set; }

    public Permission Permission { get; private set; } = null!;
}

public sealed class UserRole
{
    private UserRole()
    {
    }

    public UserRole(Guid userId, Guid roleId, DateTimeOffset assignedAtUtc)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        RoleId = roleId == Guid.Empty ? throw new ArgumentException("Role id is required.", nameof(roleId)) : roleId;
        AssignedAtUtc = assignedAtUtc;
    }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid RoleId { get; private set; }

    public Role Role { get; private set; } = null!;

    public DateTimeOffset AssignedAtUtc { get; private set; }
}

public sealed class DeviceAccessOverride
{
    private DeviceAccessOverride()
    {
    }

    public DeviceAccessOverride(Guid userId, Guid logicalDeviceId, DeviceAccessOverrideMode mode, DateTimeOffset createdAtUtc)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        Mode = mode;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid LogicalDeviceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public DeviceAccessOverrideMode Mode { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void SetMode(DeviceAccessOverrideMode mode, DateTimeOffset updatedAtUtc)
    {
        Mode = mode;
        UpdatedAtUtc = updatedAtUtc;
    }
}

public sealed class DeviceAccessTimeWindow
{
    private DeviceAccessTimeWindow()
    {
    }

    public DeviceAccessTimeWindow(Guid id, Guid userId, Guid logicalDeviceId, DayOfWeek dayOfWeek, TimeOnly startTime, TimeOnly endTime)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Time window id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        if (!Enum.IsDefined(dayOfWeek))
        {
            throw new ArgumentException("Invalid day of week.", nameof(dayOfWeek));
        }

        if (startTime == endTime)
        {
            throw new ArgumentException("Start time must not equal end time.", nameof(startTime));
        }

        DayOfWeek = dayOfWeek;
        StartTime = startTime;
        EndTime = endTime;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid LogicalDeviceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public DayOfWeek DayOfWeek { get; private set; }

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }
}

public sealed class SceneAccessOverride
{
    private SceneAccessOverride()
    {
    }

    public SceneAccessOverride(Guid userId, Guid sceneId, SceneAccessOverrideMode mode, DateTimeOffset createdAtUtc)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        SceneId = sceneId == Guid.Empty ? throw new ArgumentException("Scene id is required.", nameof(sceneId)) : sceneId;
        Mode = mode;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid SceneId { get; private set; }

    public Scene Scene { get; private set; } = null!;

    public SceneAccessOverrideMode Mode { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void SetMode(SceneAccessOverrideMode mode, DateTimeOffset updatedAtUtc)
    {
        Mode = mode;
        UpdatedAtUtc = updatedAtUtc;
    }
}

public sealed class SceneAccessTimeWindow
{
    private SceneAccessTimeWindow()
    {
    }

    public SceneAccessTimeWindow(Guid id, Guid userId, Guid sceneId, DayOfWeek dayOfWeek, TimeOnly startTime, TimeOnly endTime)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Time window id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        SceneId = sceneId == Guid.Empty ? throw new ArgumentException("Scene id is required.", nameof(sceneId)) : sceneId;
        if (!Enum.IsDefined(dayOfWeek))
        {
            throw new ArgumentException("Invalid day of week.", nameof(dayOfWeek));
        }

        if (startTime == endTime)
        {
            throw new ArgumentException("Start time must not equal end time.", nameof(startTime));
        }

        DayOfWeek = dayOfWeek;
        StartTime = startTime;
        EndTime = endTime;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid SceneId { get; private set; }

    public Scene Scene { get; private set; } = null!;

    public DayOfWeek DayOfWeek { get; private set; }

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }
}

public sealed class ExternalIdentityLink
{
    private ExternalIdentityLink()
    {
    }

    public ExternalIdentityLink(Guid id, Guid userId, string issuer, string subject, string? providerName, DateTimeOffset linkedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("External identity link id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        Issuer = NormalizeRequired(issuer, nameof(issuer));
        Subject = NormalizeRequired(subject, nameof(subject));
        ProviderName = NormalizeOptional(providerName);
        LinkedAtUtc = linkedAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public string Issuer { get; private set; } = null!;

    public string Subject { get; private set; } = null!;

    public string? ProviderName { get; private set; }

    public DateTimeOffset LinkedAtUtc { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class RefreshToken
{
    private RefreshToken()
    {
    }

    public RefreshToken(Guid id, Guid userId, Guid tokenFamilyId, string tokenHash, DateTimeOffset createdAtUtc, DateTimeOffset expiresAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Refresh token id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        TokenFamilyId = tokenFamilyId == Guid.Empty ? throw new ArgumentException("Token family id is required.", nameof(tokenFamilyId)) : tokenFamilyId;
        TokenHash = NormalizeRequired(tokenHash, nameof(tokenHash));
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public Guid TokenFamilyId { get; private set; }

    public string TokenHash { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset ExpiresAtUtc { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public string? RevocationReason { get; private set; }

    public Guid? ReplacedByTokenId { get; private set; }

    public bool IsActiveAt(DateTimeOffset utcNow)
    {
        return RevokedAtUtc is null && ExpiresAtUtc > utcNow;
    }

    public void Revoke(DateTimeOffset revokedAtUtc, string reason, Guid? replacedByTokenId)
    {
        RevokedAtUtc = revokedAtUtc;
        RevocationReason = NormalizeRequired(reason, nameof(reason));
        ReplacedByTokenId = replacedByTokenId;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class UserPushDevice
{
    private UserPushDevice()
    {
    }

    public UserPushDevice(Guid id, Guid userId, string platform, string token, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Push device id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        Platform = NormalizeRequired(platform, nameof(platform));
        Token = NormalizeRequired(token, nameof(token));
        CreatedAtUtc = createdAtUtc;
        LastSeenAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public string Platform { get; private set; } = null!;

    public string Token { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset LastSeenAtUtc { get; private set; }

    public void UpdateLastSeen(DateTimeOffset seenAtUtc)
    {
        LastSeenAtUtc = seenAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}
