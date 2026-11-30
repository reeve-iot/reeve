using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Tests;

public sealed class AuthorizationPolicyEvaluatorTests
{
    [Fact]
    public void ResolvePermissions_returns_distinct_permission_codes_from_all_roles()
    {
        var roleA = new Role(Guid.NewGuid(), "Admin", "Admin role", true);
        var roleB = new Role(Guid.NewGuid(), "Member", "Member role", true);
        var permissionView = new Permission(Guid.NewGuid(), PermissionCodes.DevicesView, "View devices", "Allows viewing devices", true);
        var permissionControl = new Permission(Guid.NewGuid(), PermissionCodes.DevicesControl, "Control devices", "Allows controlling devices", true);

        AttachRolePermissions(roleA, permissionView, permissionControl);
        AttachRolePermissions(roleB, permissionView);

        var permissions = AuthorizationPolicyEvaluator.ResolvePermissions([roleA, roleB]);

        permissions.Should().BeEquivalentTo([PermissionCodes.DevicesControl, PermissionCodes.DevicesView]);
    }

    [Fact]
    public void HasPermission_is_case_insensitive()
    {
        var result = AuthorizationPolicyEvaluator.HasPermission([PermissionCodes.DevicesView], "DEVICES.VIEW");

        result.Should().BeTrue();
    }

    [Fact]
    public void ResolveDeviceAccess_returns_hidden_when_hidden_override_exists()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess([PermissionCodes.DevicesView, PermissionCodes.DevicesControl], DeviceAccessOverrideMode.Hidden);

        result.CanView.Should().BeFalse();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.HiddenOverride);
    }

    [Fact]
    public void ResolveDeviceAccess_returns_view_only_when_view_only_override_exists()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess([], DeviceAccessOverrideMode.ViewOnly);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeFalse();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.ViewOnlyOverride);
    }

    [Fact]
    public void ResolveDeviceAccess_uses_role_permissions_without_override()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess([PermissionCodes.DevicesView, PermissionCodes.DevicesControl], null);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeTrue();
        result.ResolutionSource.Should().Be(DeviceAccessResolutionSource.RolePermissions);
    }

    [Fact]
    public void ResolveDeviceAccess_does_not_allow_control_without_control_permission()
    {
        var result = AuthorizationPolicyEvaluator.ResolveDeviceAccess([PermissionCodes.DevicesView], null);

        result.CanView.Should().BeTrue();
        result.CanControl.Should().BeFalse();
        result.OverrideMode.Should().BeNull();
    }

    private static void AttachRolePermissions(Role role, params Permission[] permissions)
    {
        var rolePermissions = (ICollection<RolePermission>)role.RolePermissions;
        foreach (var permission in permissions)
        {
            rolePermissions.Add(new RolePermission(role.Id, permission.Id));
            var mapping = rolePermissions.Last();
            typeof(RolePermission).GetProperty(nameof(RolePermission.Role))!.SetValue(mapping, role);
            typeof(RolePermission).GetProperty(nameof(RolePermission.Permission))!.SetValue(mapping, permission);
        }
    }
}
