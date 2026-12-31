using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;

namespace Reeve.Application.Tests.Authorization;

public sealed class PatScopeValidatorTests
{
    private static readonly IReadOnlyCollection<string> AllUserPermissions = PermissionCodes.All.ToList();
    private static readonly IReadOnlyCollection<string> MinimalPermissions = new[] { PermissionCodes.DevicesView };

    private static PatScopeValidator CreateValidator(
        IReadOnlyCollection<Guid>? missingDeviceIds = null,
        IReadOnlyCollection<Guid>? missingGroupIds = null)
    {
        var lookup = Substitute.For<IPatScopeDeviceLookup>();
        lookup.FindMissingDeviceIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(missingDeviceIds ?? Array.Empty<Guid>());
        lookup.FindMissingGroupIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(missingGroupIds ?? Array.Empty<Guid>());
        return new PatScopeValidator(lookup);
    }

    [Fact]
    public async Task Validate_wildcard_scope_is_valid()
    {
        var validator = CreateValidator();
        var scope = PatScope.FullAccess;

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_a_scope_entirely_within_the_ceiling_is_valid()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit([.. PatCapabilityCeiling.Allowed]),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_explicit_known_permissions_that_user_has_is_valid_no_warnings()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView, PermissionCodes.DevicesControl }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_permission_user_lacks_produces_warning_not_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView, PermissionCodes.NotificationsSend }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, new[] { PermissionCodes.DevicesView });

        result.IsValid.Should().BeTrue("accept-with-warning: no error should be emitted");
        result.Warnings.Should().HaveCount(1);
        result.Warnings[0].Should().Contain(PermissionCodes.NotificationsSend);
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_multiple_missing_permissions_produce_one_warning_each()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[]
            {
                PermissionCodes.DevicesView,
                PermissionCodes.NotificationsSend,
                PermissionCodes.UtilityView,
            }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, new[] { PermissionCodes.DevicesView });

        result.IsValid.Should().BeTrue();
        result.Warnings.Should().HaveCount(2);
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_unknown_permission_code_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { "read:devices" }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Property.Should().Contain("permissions");
        result.Errors[0].Message.Should().Contain("read:devices");
    }

    [Fact]
    public async Task Validate_empty_permission_code_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { "" }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Property.Should().Contain("permissions");
    }

    [Fact]
    public async Task Validate_whitespace_permission_code_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { "   " }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
    }

    [Fact]
    public async Task Validate_malformed_no_colon_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit(new[] { "admin:*" }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors[0].Message.Should().Contain("admin:*");
    }

    [Fact]
    public async Task Validate_device_filter_all_mode_is_valid()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validate_groups_mode_with_valid_group_ids_is_valid()
    {
        var groupId = Guid.NewGuid();
        var validator = CreateValidator(missingGroupIds: Array.Empty<Guid>());
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { groupId } });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validate_groups_mode_with_unknown_group_id_produces_error()
    {
        var unknownGroupId = Guid.NewGuid();
        var validator = CreateValidator(missingGroupIds: new[] { unknownGroupId });
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { unknownGroupId } });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Property.Should().Contain("groupIds");
        result.Errors[0].Message.Should().Contain(unknownGroupId.ToString());
    }

    [Fact]
    public async Task Validate_groups_mode_empty_group_ids_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = Array.Empty<Guid>() });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Property.Should().Contain("groupIds");
    }

    [Fact]
    public async Task Validate_groups_mode_null_group_ids_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = null });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors[0].Property.Should().Contain("groupIds");
    }

    [Fact]
    public async Task Validate_devices_mode_with_valid_device_ids_is_valid()
    {
        var deviceId = Guid.NewGuid();
        var validator = CreateValidator(missingDeviceIds: Array.Empty<Guid>());
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { deviceId } });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validate_devices_mode_with_unknown_device_id_produces_error()
    {
        var unknownId = Guid.NewGuid();
        var validator = CreateValidator(missingDeviceIds: new[] { unknownId });
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { unknownId } });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(1);
        result.Errors[0].Property.Should().Contain("deviceIds");
        result.Errors[0].Message.Should().Contain(unknownId.ToString());
    }

    [Fact]
    public async Task Validate_devices_mode_empty_device_ids_produces_error()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = Array.Empty<Guid>() });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeFalse();
        result.Errors[0].Property.Should().Contain("deviceIds");
    }

    [Fact]
    public void PermissionFilter_intersect_returns_intersection_not_superset()
    {
        var filter = PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView, PermissionCodes.DevicesControl, PermissionCodes.AuditView });
        var userPermissions = new[] { PermissionCodes.DevicesControl, PermissionCodes.AuditView, PermissionCodes.UsersManage };

        var effective = filter.Intersect(userPermissions);

        effective.Should().BeEquivalentTo(new[] { PermissionCodes.DevicesControl, PermissionCodes.AuditView });
        effective.Should().NotContain(PermissionCodes.DevicesView, "user does not have devices.view");
        effective.Should().NotContain(PermissionCodes.UsersManage, "token does not list users.manage");
    }

    [Fact]
    public void PermissionFilter_intersect_wildcard_returns_all_user_permissions()
    {
        var filter = PatPermissionFilter.Wildcard;
        var userPermissions = new[] { PermissionCodes.DevicesView, PermissionCodes.DevicesControl };

        var effective = filter.Intersect(userPermissions);

        effective.Should().BeEquivalentTo(userPermissions);
    }

    [Fact]
    public void PermissionFilter_intersect_explicit_star_in_codes_acts_as_explicit_list()
    {
        var filter = PatPermissionFilter.Explicit(new[] { "*" });
        var userPermissions = new[] { PermissionCodes.DevicesView };

        var effective = filter.Intersect(userPermissions);

        effective.Should().BeEmpty("'*' is not a known permission code and won't match any user permission");
    }

    [Fact]
    public void PermissionFilter_intersect_disjoint_sets_returns_empty()
    {
        var filter = PatPermissionFilter.Explicit(new[] { PermissionCodes.AuditView, PermissionCodes.UsersManage });
        var userPermissions = new[] { PermissionCodes.DevicesView };

        var effective = filter.Intersect(userPermissions);

        effective.Should().BeEmpty();
    }

    [Fact]
    public void PermissionFilter_intersect_empty_user_returns_empty()
    {
        var filter = PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView });

        var effective = filter.Intersect(Array.Empty<string>());

        effective.Should().BeEmpty();
    }

    [Fact]
    public void PatScopeParser_null_json_returns_null()
    {
        var errors = new List<PatScopeValidationError>();
        var scope = PatScopeParser.Parse(null, errors);

        scope.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void PatScopeParser_empty_json_returns_null()
    {
        var errors = new List<PatScopeValidationError>();
        var scope = PatScopeParser.Parse("   ", errors);

        scope.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void PatScopeParser_malformed_json_adds_error_and_returns_null()
    {
        var errors = new List<PatScopeValidationError>();
        var scope = PatScopeParser.Parse("{invalid json}", errors);

        scope.Should().BeNull();
        errors.Should().HaveCount(1);
        errors[0].Property.Should().Be("scopes");
    }

    [Fact]
    public void PatScopeParser_valid_full_access_json_parses()
    {
        var errors = new List<PatScopeValidationError>();
        var json = PatScopeJson.Serialize(PatScope.FullAccess);
        var scope = PatScopeParser.Parse(json, errors);

        scope.Should().NotBeNull();
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(PermissionCodes.AutomationsManage, true)]
    [InlineData(PermissionCodes.HelpersManage, true)]
    [InlineData(PermissionCodes.BlueprintsInstall, true)]
    [InlineData(PermissionCodes.DevicesControl, false)]
    public async Task Validate_warns_that_a_device_filtered_token_cannot_author(string permission, bool warned)
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit([permission]),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.IsValid.Should().BeTrue();
        result.Warnings.Should().HaveCount(warned ? 1 : 0);
    }

    [Fact]
    public async Task Validate_warns_a_device_filtered_token_with_every_permission()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = [Guid.NewGuid()] });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.Warnings.Should().ContainSingle().Which.Should().Contain("cannot create");
    }

    [Fact]
    public async Task Validate_tells_a_device_filtered_token_that_may_only_install_blueprints_that_it_cannot()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            PatPermissionFilter.Explicit([PermissionCodes.BlueprintsInstall]),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] });

        var result = await validator.ValidateAsync(scope, AllUserPermissions);

        result.Warnings.Should().Contain(warning => warning.Contains("install blueprints"));
    }

    [Fact]
    public async Task Validate_refuses_more_permission_codes_than_exist_with_one_error_and_without_reading_them()
    {
        var validator = CreateValidator();
        var scope = new PatScope(
            new PatPermissionFilter
            {
                IsWildcard = false,
                Codes = Enumerable.Repeat(PermissionCodes.AutomationsManage, PermissionCodes.All.Count + 1).ToArray(),
            },
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] });

        var result = await validator.ValidateAsync(scope, []);

        result.Errors.Where(error => error.Property.StartsWith("scopes.permissions", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Property.Should().Be("scopes.permissions");
        result.Warnings.Should().BeEmpty();
    }
}
