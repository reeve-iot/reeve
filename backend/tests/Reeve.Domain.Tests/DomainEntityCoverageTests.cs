using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class DomainEntityCoverageTests
{
    [Fact]
    public void Home_constructor_rejects_empty_id()
    {
        var action = () => new Home(Guid.Empty, "My Home", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Home_Rename_normalizes_name()
    {
        var home = new Home(Guid.NewGuid(), "Old", DateTimeOffset.UtcNow);

        home.Rename(" New Name ");

        home.Name.Should().Be("New Name");
    }

    [Fact]
    public void Home_Rename_rejects_blank_name()
    {
        var home = new Home(Guid.NewGuid(), "Name", DateTimeOffset.UtcNow);

        var action = () => home.Rename("  ");

        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Room_constructor_rejects_empty_id()
    {
        var action = () => new Room(Guid.Empty, Guid.NewGuid(), "Kitchen", 1, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Room_constructor_rejects_empty_homeId()
    {
        var action = () => new Room(Guid.NewGuid(), Guid.Empty, "Kitchen", 1, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("homeId");
    }

    [Fact]
    public void Room_constructor_rejects_blank_name()
    {
        var action = () => new Room(Guid.NewGuid(), Guid.NewGuid(), "  ", 1, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Room_constructor_sets_properties()
    {
        var id = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var room = new Room(id, homeId, " Kitchen ", 3, " sink ", now);

        room.Id.Should().Be(id);
        room.HomeId.Should().Be(homeId);
        room.Name.Should().Be("Kitchen");
        room.SortOrder.Should().Be(3);
        room.Icon.Should().Be("sink");
        room.CreatedAtUtc.Should().Be(now);
    }

    [Fact]
    public void Room_constructor_normalizes_optional_icon_to_null()
    {
        var room = new Room(Guid.NewGuid(), Guid.NewGuid(), "Room", 0, "  ", DateTimeOffset.UtcNow);

        room.Icon.Should().BeNull();
    }

    [Fact]
    public void DeviceCurrentState_constructor_rejects_empty_deviceId()
    {
        var action = () => new DeviceCurrentState(Guid.Empty, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("deviceSourceId");
    }

    [Fact]
    public void DeviceCurrentState_Update_replaces_state_json_and_advances_timestamps()
    {
        var deviceId = Guid.NewGuid();
        var initial = JsonDocument.Parse("{\"state\":\"off\"}");
        var state = new DeviceCurrentState(deviceId, initial, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var newJson = JsonDocument.Parse("{\"state\":\"on\",\"brightness\":80}");
        var capturedAt = DateTimeOffset.UtcNow.AddMinutes(1);

        state.Update(newJson, capturedAt, capturedAt.AddMilliseconds(50));

        state.RawPayloadJson.Should().BeSameAs(newJson);
        state.CapturedAtUtc.Should().Be(capturedAt);
        state.LastSeenAtUtc.Should().Be(capturedAt.AddMilliseconds(50));
    }

    [Fact]
    public void DeviceCurrentState_Update_with_same_reference_does_not_dispose()
    {
        var deviceId = Guid.NewGuid();
        var json = JsonDocument.Parse("{\"state\":\"on\"}");
        var state = new DeviceCurrentState(deviceId, json, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow.AddMinutes(1);

        state.Update(json, now, now.AddSeconds(1));

        state.RawPayloadJson.Should().BeSameAs(json);
        state.CapturedAtUtc.Should().Be(now);
    }

    [Fact]
    public void IntegrationStatus_constructor_with_kind_rejects_empty_id()
    {
        var action = () => new IntegrationStatus(Guid.Empty, IntegrationKind.Oidc, IntegrationHealthStatus.Unknown, null, null);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void IntegrationStatus_Update_records_lastSuccessfulCheck_when_healthy()
    {
        var now = DateTimeOffset.UtcNow;
        var status = new IntegrationStatus(Guid.NewGuid(), IntegrationKind.Oidc, IntegrationHealthStatus.Unknown, null, null);
        var checkTime = now.AddMinutes(5);

        status.Update(IntegrationHealthStatus.Healthy, checkTime, "connected");

        status.HealthStatus.Should().Be(IntegrationHealthStatus.Healthy);
        status.LastSuccessfulCheckAtUtc.Should().Be(checkTime);
        status.Message.Should().Be("connected");
    }

    [Fact]
    public void IntegrationStatus_constructor_with_pluginInstanceId_rejects_empty_id()
    {
        var action = () => new IntegrationStatus(Guid.Empty, Guid.NewGuid(), IntegrationHealthStatus.Unknown, null, null);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void IntegrationStatus_constructor_with_pluginInstanceId_rejects_empty_pluginInstanceId()
    {
        var action = () => new IntegrationStatus(Guid.NewGuid(), Guid.Empty, IntegrationHealthStatus.Unknown, null, null);

        action.Should().Throw<ArgumentException>().WithParameterName("pluginInstanceId");
    }

    [Fact]
    public void IntegrationStatus_Update_does_not_advance_lastSuccessfulCheck_when_unhealthy()
    {
        var originalCheck = DateTimeOffset.UtcNow.AddMinutes(-10);
        var status = new IntegrationStatus(Guid.NewGuid(), Guid.NewGuid(), IntegrationHealthStatus.Healthy, originalCheck, "was ok");

        status.Update(IntegrationHealthStatus.Unhealthy, null, "timeout");

        status.HealthStatus.Should().Be(IntegrationHealthStatus.Unhealthy);
        status.LastSuccessfulCheckAtUtc.Should().BeNull();
        status.Message.Should().Be("timeout");
    }

    [Fact]
    public void IntegrationStatus_Update_normalizes_message_whitespace_to_null()
    {
        var status = new IntegrationStatus(Guid.NewGuid(), IntegrationKind.Oidc, IntegrationHealthStatus.Unknown, null, "old");

        status.Update(IntegrationHealthStatus.Unhealthy, null, "   ");

        status.HealthStatus.Should().Be(IntegrationHealthStatus.Unhealthy);
        status.Message.Should().BeNull();
        status.LastSuccessfulCheckAtUtc.Should().BeNull();
    }

    [Fact]
    public void IntegrationEventLog_constructor_with_kind_rejects_empty_id()
    {
        var action = () => new IntegrationEventLog(Guid.Empty, IntegrationKind.Oidc, DateTimeOffset.UtcNow, "info", "code", null);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void IntegrationEventLog_constructor_with_kind_rejects_blank_severity()
    {
        var action = () => new IntegrationEventLog(Guid.NewGuid(), IntegrationKind.Oidc, DateTimeOffset.UtcNow, "  ", "code", null);

        action.Should().Throw<ArgumentException>().WithParameterName("severity");
    }

    [Fact]
    public void IntegrationEventLog_constructor_with_kind_rejects_blank_eventCode()
    {
        var action = () => new IntegrationEventLog(Guid.NewGuid(), IntegrationKind.Oidc, DateTimeOffset.UtcNow, "info", "  ", null);

        action.Should().Throw<ArgumentException>().WithParameterName("eventCode");
    }

    [Fact]
    public void IntegrationEventLog_constructor_with_pluginInstanceId_rejects_empty_id()
    {
        var action = () => new IntegrationEventLog(Guid.Empty, Guid.NewGuid(), DateTimeOffset.UtcNow, "info", "code", null);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void IntegrationEventLog_constructor_with_pluginInstanceId_rejects_empty_pluginInstanceId()
    {
        var action = () => new IntegrationEventLog(Guid.NewGuid(), Guid.Empty, DateTimeOffset.UtcNow, "info", "code", null);

        action.Should().Throw<ArgumentException>().WithParameterName("pluginInstanceId");
    }

    [Fact]
    public void IntegrationEventLog_normalizes_whitespace_in_severity_and_eventCode()
    {
        var now = DateTimeOffset.UtcNow;

        var log = new IntegrationEventLog(Guid.NewGuid(), Guid.NewGuid(), now, " warning ", " bridge.down ", " summary ");

        log.Severity.Should().Be("warning");
        log.EventCode.Should().Be("bridge.down");
        log.PayloadSummary.Should().Be("summary");
    }

    [Fact]
    public void IntegrationEventLog_with_kind_tracks_integration_type_with_optional_payload()
    {
        var now = DateTimeOffset.UtcNow;

        var log = new IntegrationEventLog(Guid.NewGuid(), IntegrationKind.Oidc, now, "error", "device.lost", null);

        log.IntegrationKind.Should().Be(IntegrationKind.Oidc);
        log.PluginInstanceId.Should().BeNull();
        log.PayloadSummary.Should().BeNull();
    }

    [Fact]
    public void User_constructor_rejects_empty_id()
    {
        var action = () => new User(Guid.Empty, "admin", "Admin", null, UserStatus.Active, false);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void User_constructor_rejects_blank_userName()
    {
        var action = () => new User(Guid.NewGuid(), "  ", "Admin", null, UserStatus.Active, false);

        action.Should().Throw<ArgumentException>().WithParameterName("userName");
    }

    [Fact]
    public void User_constructor_rejects_blank_displayName()
    {
        var action = () => new User(Guid.NewGuid(), "admin", "  ", null, UserStatus.Active, false);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }

    [Fact]
    public void User_constructor_sets_properties()
    {
        var id = Guid.NewGuid();

        var user = new User(id, " admin ", " Admin User ", " admin@example.com ", UserStatus.Active, true);

        user.Id.Should().Be(id);
        user.UserName.Should().Be("admin");
        user.NormalizedUserName.Should().Be("ADMIN");
        user.DisplayName.Should().Be("Admin User");
        user.Email.Should().Be("admin@example.com");
        user.Status.Should().Be(UserStatus.Active);
        user.IsBuiltInAdministrator.Should().BeTrue();
        user.UserRoles.Should().BeEmpty();
        user.ExternalIdentityLinks.Should().BeEmpty();
    }

    [Fact]
    public void User_constructor_normalizes_optional_email_to_null()
    {
        var user = new User(Guid.NewGuid(), "admin", "Admin", "  ", UserStatus.Active, false);

        user.Email.Should().BeNull();
    }

    [Fact]
    public void User_UpdateProfile_changes_displayName_trims_whitespace_and_normalizes_email()
    {
        var user = new User(Guid.NewGuid(), "alice", "Old Name", "old@example.com", UserStatus.Active, false);

        user.UpdateProfile(" New Name ", " new@example.com ");

        user.DisplayName.Should().Be("New Name");
        user.Email.Should().Be("new@example.com");
    }

    [Fact]
    public void User_UpdateProfile_sets_email_to_null_when_blank()
    {
        var user = new User(Guid.NewGuid(), "alice", "Alice", "alice@example.com", UserStatus.Active, false);

        user.UpdateProfile("Alice", "   ");

        user.Email.Should().BeNull();
    }

    [Fact]
    public void User_SetStatus_to_Disabled_prevents_active_access()
    {
        var user = new User(Guid.NewGuid(), "bob", "Bob", null, UserStatus.Active, false);

        user.SetStatus(UserStatus.Disabled);

        user.Status.Should().Be(UserStatus.Disabled);
    }

    [Fact]
    public void LocalCredential_constructor_rejects_empty_userId()
    {
        var action = () => new LocalCredential(Guid.Empty, "hash", false, false, DateTimeOffset.UtcNow, null);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void LocalCredential_constructor_rejects_blank_passwordHash()
    {
        var action = () => new LocalCredential(Guid.NewGuid(), "  ", false, false, DateTimeOffset.UtcNow, null);

        action.Should().Throw<ArgumentException>().WithParameterName("passwordHash");
    }

    [Fact]
    public void LocalCredential_ChangePassword_clears_mustChangePassword_and_bootstrap_flags()
    {
        var userId = Guid.NewGuid();
        var credential = new LocalCredential(userId, "old-hash", true, true, DateTimeOffset.UtcNow, null);
        var changedAt = DateTimeOffset.UtcNow.AddSeconds(30);

        credential.ChangePassword("new-hash", changedAt);

        credential.PasswordHash.Should().Be("new-hash");
        credential.MustChangePassword.Should().BeFalse();
        credential.IsBootstrapCredential.Should().BeFalse();
        credential.PasswordChangedAtUtc.Should().Be(changedAt);
    }

    [Fact]
    public void Role_constructor_rejects_empty_id()
    {
        var action = () => new Role(Guid.Empty, "Admin", "Admin role", false);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Role_constructor_rejects_blank_name()
    {
        var action = () => new Role(Guid.NewGuid(), "  ", "Admin role", false);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void Role_constructor_rejects_blank_description()
    {
        var action = () => new Role(Guid.NewGuid(), "Admin", "  ", false);

        action.Should().Throw<ArgumentException>().WithParameterName("description");
    }

    [Fact]
    public void Role_constructor_sets_properties()
    {
        var id = Guid.NewGuid();

        var role = new Role(id, " Admin ", " Admin description ", true);

        role.Id.Should().Be(id);
        role.Name.Should().Be("Admin");
        role.NormalizedName.Should().Be("ADMIN");
        role.Description.Should().Be("Admin description");
        role.IsSystem.Should().BeTrue();
        role.RolePermissions.Should().BeEmpty();
        role.UserRoles.Should().BeEmpty();
    }

    [Fact]
    public void Role_UpdateDefinition_changes_name_and_description()
    {
        var role = new Role(Guid.NewGuid(), "OldName", "Old desc", false);

        role.UpdateDefinition(" New Name ", " New description ");

        role.Name.Should().Be("New Name");
        role.NormalizedName.Should().Be("NEW NAME");
        role.Description.Should().Be("New description");
    }

    [Fact]
    public void Role_UpdateDefinition_rejects_blank_name()
    {
        var role = new Role(Guid.NewGuid(), "Name", "Desc", false);

        var action = () => role.UpdateDefinition("  ", "Desc");

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void Permission_constructor_rejects_empty_id()
    {
        var action = () => new Permission(Guid.Empty, "devices.view", "View Devices", "See devices", false);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Permission_constructor_rejects_blank_code()
    {
        var action = () => new Permission(Guid.NewGuid(), "  ", "View Devices", "See devices", false);

        action.Should().Throw<ArgumentException>().WithParameterName("code");
    }

    [Fact]
    public void Permission_constructor_rejects_blank_displayName()
    {
        var action = () => new Permission(Guid.NewGuid(), "devices.view", "  ", "See devices", false);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }

    [Fact]
    public void Permission_constructor_rejects_blank_description()
    {
        var action = () => new Permission(Guid.NewGuid(), "devices.view", "View Devices", "  ", false);

        action.Should().Throw<ArgumentException>().WithParameterName("description");
    }

    [Fact]
    public void Permission_constructor_sets_properties_and_lowercases_code()
    {
        var id = Guid.NewGuid();

        var permission = new Permission(id, " Devices.View ", " View Devices ", " Can see all devices ", true);

        permission.Id.Should().Be(id);
        permission.Code.Should().Be("devices.view");
        permission.DisplayName.Should().Be("View Devices");
        permission.Description.Should().Be("Can see all devices");
        permission.IsSystem.Should().BeTrue();
        permission.RolePermissions.Should().BeEmpty();
    }

    [Fact]
    public void RolePermission_constructor_rejects_empty_roleId()
    {
        var action = () => new RolePermission(Guid.Empty, Guid.NewGuid());

        action.Should().Throw<ArgumentException>().WithParameterName("roleId");
    }

    [Fact]
    public void RolePermission_constructor_rejects_empty_permissionId()
    {
        var action = () => new RolePermission(Guid.NewGuid(), Guid.Empty);

        action.Should().Throw<ArgumentException>().WithParameterName("permissionId");
    }

    [Fact]
    public void UserRole_constructor_rejects_empty_userId()
    {
        var action = () => new UserRole(Guid.Empty, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void UserRole_constructor_rejects_empty_roleId()
    {
        var action = () => new UserRole(Guid.NewGuid(), Guid.Empty, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("roleId");
    }

    [Fact]
    public void DeviceAccessOverride_constructor_rejects_empty_userId()
    {
        var action = () => new DeviceAccessOverride(Guid.Empty, Guid.NewGuid(), DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void DeviceAccessOverride_constructor_rejects_empty_deviceId()
    {
        var action = () => new DeviceAccessOverride(Guid.NewGuid(), Guid.Empty, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void DeviceAccessOverride_SetMode_upgrades_restriction_level_and_updates_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var dao = new DeviceAccessOverride(Guid.NewGuid(), Guid.NewGuid(), DeviceAccessOverrideMode.ViewOnly, now);
        var updatedAt = now.AddMinutes(5);

        dao.SetMode(DeviceAccessOverrideMode.Hidden, updatedAt);

        dao.Mode.Should().Be(DeviceAccessOverrideMode.Hidden);
        dao.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void RefreshToken_constructor_rejects_empty_id()
    {
        var action = () => new RefreshToken(Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void RefreshToken_constructor_rejects_empty_userId()
    {
        var action = () => new RefreshToken(Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void RefreshToken_constructor_rejects_empty_tokenFamilyId()
    {
        var action = () => new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        action.Should().Throw<ArgumentException>().WithParameterName("tokenFamilyId");
    }

    [Fact]
    public void RefreshToken_constructor_rejects_blank_tokenHash()
    {
        var action = () => new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "  ", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        action.Should().Throw<ArgumentException>().WithParameterName("tokenHash");
    }

    [Fact]
    public void RefreshToken_IsActiveAt_returns_true_when_within_validity_window_and_not_revoked()
    {
        var now = DateTimeOffset.UtcNow;
        var token = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hash", now, now.AddHours(1));

        token.IsActiveAt(now.AddMinutes(30)).Should().BeTrue();
    }

    [Fact]
    public void RefreshToken_Revoke_with_replacement_records_successor_token_id_for_rotation()
    {
        var now = DateTimeOffset.UtcNow;
        var token = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hash", now, now.AddHours(1));
        var replacementId = Guid.NewGuid();

        token.Revoke(now.AddMinutes(30), "rotated", replacementId);

        token.RevokedAtUtc.Should().NotBeNull();
        token.RevocationReason.Should().Be("rotated");
        token.ReplacedByTokenId.Should().Be(replacementId);
        token.IsActiveAt(now.AddMinutes(31)).Should().BeFalse();
    }

    [Fact]
    public void RefreshToken_IsActiveAt_returns_false_when_expired()
    {
        var now = DateTimeOffset.UtcNow;
        var token = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hash", now, now.AddMinutes(5));

        token.IsActiveAt(now.AddMinutes(10)).Should().BeFalse();
    }

    [Fact]
    public void RefreshToken_Revoke_rejects_blank_reason()
    {
        var token = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        var action = () => token.Revoke(DateTimeOffset.UtcNow, "  ", null);

        action.Should().Throw<ArgumentException>().WithParameterName("reason");
    }

    [Fact]
    public void RefreshToken_Revoke_without_replacement_sets_null_replacedBy()
    {
        var token = new RefreshToken(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
        var revokedAt = DateTimeOffset.UtcNow;

        token.Revoke(revokedAt, "expired", null);

        token.RevokedAtUtc.Should().Be(revokedAt);
        token.RevocationReason.Should().Be("expired");
        token.ReplacedByTokenId.Should().BeNull();
        token.IsActiveAt(revokedAt).Should().BeFalse();
    }

    [Fact]
    public void ExternalIdentityLink_constructor_rejects_empty_id()
    {
        var action = () => new ExternalIdentityLink(Guid.Empty, Guid.NewGuid(), "issuer", "sub", null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void ExternalIdentityLink_constructor_rejects_empty_userId()
    {
        var action = () => new ExternalIdentityLink(Guid.NewGuid(), Guid.Empty, "issuer", "sub", null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void ExternalIdentityLink_constructor_rejects_blank_issuer()
    {
        var action = () => new ExternalIdentityLink(Guid.NewGuid(), Guid.NewGuid(), "  ", "sub", null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("issuer");
    }

    [Fact]
    public void ExternalIdentityLink_constructor_rejects_blank_subject()
    {
        var action = () => new ExternalIdentityLink(Guid.NewGuid(), Guid.NewGuid(), "issuer", "  ", null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("subject");
    }

    [Fact]
    public void UserDashboard_constructor_rejects_empty_id()
    {
        var action = () => new UserDashboard(Guid.Empty, Guid.NewGuid(), "My Dashboard", "{}", 1, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void UserDashboard_constructor_rejects_empty_userId()
    {
        var action = () => new UserDashboard(Guid.NewGuid(), Guid.Empty, "My Dashboard", "{}", 1, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void UserDashboard_constructor_rejects_blank_name()
    {
        var action = () => new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "  ", "{}", 1, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void UserDashboard_constructor_rejects_blank_definitionJson()
    {
        var action = () => new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "My Dashboard", "  ", 1, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("definitionJson");
    }

    [Fact]
    public void UserDashboard_Update_changes_name_definition_sortOrder_and_advances_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var dashboard = new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "Old Name", "{}", 1, now);
        var updatedAt = now.AddMinutes(5);

        dashboard.Update(" New Name ", " {\"widgets\":[]} ", 10, updatedAt);

        dashboard.Name.Should().Be("New Name");
        dashboard.DefinitionJson.Should().Be("{\"widgets\":[]}");
        dashboard.SortOrder.Should().Be(10);
        dashboard.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void UserDashboard_Update_rejects_blank_name()
    {
        var dashboard = new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "Board", "{}", 0, DateTimeOffset.UtcNow);

        var action = () => dashboard.Update("  ", "{}", 0, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void UserDashboard_Update_rejects_blank_definitionJson()
    {
        var dashboard = new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "Board", "{}", 0, DateTimeOffset.UtcNow);

        var action = () => dashboard.Update("Board", "  ", 0, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("definitionJson");
    }

    [Fact]
    public void SharedDashboard_constructor_rejects_empty_id()
    {
        var action = () => new SharedDashboard(Guid.Empty, "Public", "{}", false, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void SharedDashboard_constructor_rejects_blank_name()
    {
        var action = () => new SharedDashboard(Guid.NewGuid(), "  ", "{}", false, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void SharedDashboard_constructor_rejects_blank_definitionJson()
    {
        var action = () => new SharedDashboard(Guid.NewGuid(), "Public", "  ", false, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("definitionJson");
    }

    [Fact]
    public void SharedDashboard_Update_changes_name_and_definition_and_advances_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var dashboard = new SharedDashboard(Guid.NewGuid(), "Old", "{}", false, now);
        var updatedAt = now.AddMinutes(3);

        dashboard.Update(" New Global ", " {\"cols\":3} ", updatedAt);

        dashboard.Name.Should().Be("New Global");
        dashboard.DefinitionJson.Should().Be("{\"cols\":3}");
        dashboard.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void SharedDashboard_Update_rejects_blank_name()
    {
        var dashboard = new SharedDashboard(Guid.NewGuid(), "Board", "{}", false, DateTimeOffset.UtcNow);

        var action = () => dashboard.Update("  ", "{}", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void SharedDashboard_Update_rejects_blank_definitionJson()
    {
        var dashboard = new SharedDashboard(Guid.NewGuid(), "Board", "{}", false, DateTimeOffset.UtcNow);

        var action = () => dashboard.Update("Board", "  ", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("definitionJson");
    }

    [Fact]
    public void UserPinnedDashboard_constructor_rejects_empty_userId()
    {
        var action = () => new UserPinnedDashboard(Guid.Empty, Guid.NewGuid(), 1);

        action.Should().Throw<ArgumentException>().WithParameterName("userId");
    }

    [Fact]
    public void UserPinnedDashboard_constructor_rejects_empty_sharedDashboardId()
    {
        var action = () => new UserPinnedDashboard(Guid.NewGuid(), Guid.Empty, 1);

        action.Should().Throw<ArgumentException>().WithParameterName("sharedDashboardId");
    }

    [Fact]
    public void UserPinnedDashboard_SetSortOrder_reorders_dashboard_in_user_sidebar()
    {
        var pinned = new UserPinnedDashboard(Guid.NewGuid(), Guid.NewGuid(), 3);

        pinned.SetSortOrder(7);

        pinned.SortOrder.Should().Be(7);
    }

    [Fact]
    public void PluginInstance_constructor_rejects_empty_id()
    {
        var action = () => new PluginInstance(Guid.Empty, "zigbee2mqtt", "Zigbee", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void PluginInstance_constructor_rejects_blank_pluginTypeId()
    {
        var action = () => new PluginInstance(Guid.NewGuid(), "  ", "Zigbee", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("pluginTypeId");
    }

    [Fact]
    public void PluginInstance_constructor_rejects_blank_displayName()
    {
        var action = () => new PluginInstance(Guid.NewGuid(), "zigbee2mqtt", "  ", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }

    [Fact]
    public void PluginInstance_SetEnabled_false_stops_integration_and_records_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = new PluginInstance(Guid.NewGuid(), "zigbee2mqtt", "Zigbee Bridge", true, now);
        var disabledAt = now.AddMinutes(10);

        instance.SetEnabled(false, disabledAt);

        instance.IsEnabled.Should().BeFalse();
        instance.UpdatedAtUtc.Should().Be(disabledAt);
    }

    [Fact]
    public void PluginInstance_UpdateDisplayName_changes_name_and_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = new PluginInstance(Guid.NewGuid(), "type", "Old Name", true, now);
        var updatedAt = now.AddMinutes(1);

        instance.UpdateDisplayName(" New Name ", updatedAt);

        instance.DisplayName.Should().Be("New Name");
        instance.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void PluginInstance_UpdateDisplayName_rejects_blank_name()
    {
        var instance = new PluginInstance(Guid.NewGuid(), "type", "Name", true, DateTimeOffset.UtcNow);

        var action = () => instance.UpdateDisplayName("  ", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }

    [Fact]
    public void PluginInstance_SetEnabled_toggles_state()
    {
        var now = DateTimeOffset.UtcNow;
        var instance = new PluginInstance(Guid.NewGuid(), "type", "Name", true, now);
        var updatedAt = now.AddMinutes(1);

        instance.SetEnabled(false, updatedAt);

        instance.IsEnabled.Should().BeFalse();
        instance.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void DeviceCloudExposure_constructor_rejects_empty_deviceId()
    {
        var action = () => new DeviceCloudExposure(Guid.Empty, Guid.NewGuid(), null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void DeviceCloudExposure_constructor_rejects_empty_pluginInstanceId()
    {
        var action = () => new DeviceCloudExposure(Guid.NewGuid(), Guid.Empty, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("pluginInstanceId");
    }

    [Fact]
    public void DeviceCloudExposure_Update_changes_metadata_and_updates_timestamp()
    {
        var deviceId = Guid.NewGuid();
        var pluginId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var initialJson = JsonDocument.Parse("{\"isExposed\":false}");
        var metadata = new DeviceCloudExposure(deviceId, pluginId, initialJson, now);
        var newJson = JsonDocument.Parse("{\"isExposed\":true,\"features\":{\"onOff\":true}}");
        var updatedAt = now.AddMinutes(2);

        metadata.Update(pluginId, newJson, updatedAt);

        metadata.MetadataJson.Should().BeSameAs(newJson);
        metadata.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void DeviceCloudExposure_Update_with_null_metadata_clears_json()
    {
        var deviceId = Guid.NewGuid();
        var pluginId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var metadata = new DeviceCloudExposure(deviceId, pluginId, null, now);

        metadata.Update(pluginId, null, now.AddMinutes(1));

        metadata.MetadataJson.Should().BeNull();
    }

    [Fact]
    public void IntegrationSetting_constructor_rejects_empty_id()
    {
        var action = () => new IntegrationSetting(Guid.Empty, "zigbee", "host", "\"localhost\"", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void IntegrationSetting_constructor_rejects_blank_integrationKey()
    {
        var action = () => new IntegrationSetting(Guid.NewGuid(), "  ", "host", "\"localhost\"", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("integrationKey");
    }

    [Fact]
    public void IntegrationSetting_constructor_rejects_blank_settingKey()
    {
        var action = () => new IntegrationSetting(Guid.NewGuid(), "zigbee", "  ", "\"localhost\"", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("settingKey");
    }

    [Fact]
    public void IntegrationSetting_constructor_rejects_blank_valueJson()
    {
        var action = () => new IntegrationSetting(Guid.NewGuid(), "zigbee", "host", "  ", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("valueJson");
    }

    [Fact]
    public void IntegrationSetting_normalizes_whitespace_in_keys_and_value()
    {
        var now = DateTimeOffset.UtcNow;

        var setting = new IntegrationSetting(Guid.NewGuid(), " zigbee ", " host ", " \"localhost\" ", now);

        setting.IntegrationKey.Should().Be("zigbee");
        setting.SettingKey.Should().Be("host");
        setting.ValueJson.Should().Be("\"localhost\"");
    }

    [Fact]
    public void IntegrationSetting_UpdateValue_changes_value_and_timestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var setting = new IntegrationSetting(Guid.NewGuid(), "zigbee", "host", "\"old\"", now);
        var updatedAt = now.AddMinutes(1);

        setting.UpdateValue(" \"new\" ", updatedAt);

        setting.ValueJson.Should().Be("\"new\"");
        setting.UpdatedAtUtc.Should().Be(updatedAt);
    }

    [Fact]
    public void IntegrationSetting_UpdateValue_rejects_blank_value()
    {
        var setting = new IntegrationSetting(Guid.NewGuid(), "zigbee", "host", "\"old\"", DateTimeOffset.UtcNow);

        var action = () => setting.UpdateValue("  ", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("valueJson");
    }

    [Fact]
    public void DeviceCommandLog_constructor_rejects_empty_id()
    {
        var action = () => new DeviceCommandLog(Guid.Empty, Guid.NewGuid(), null, "toggle", null, CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void DeviceCommandLog_constructor_rejects_empty_deviceId()
    {
        var action = () => new DeviceCommandLog(Guid.NewGuid(), Guid.Empty, null, "toggle", null, CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void DeviceCommandLog_constructor_rejects_blank_commandName()
    {
        var action = () => new DeviceCommandLog(Guid.NewGuid(), Guid.NewGuid(), null, "  ", null, CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("commandName");
    }

    [Fact]
    public void DeviceCommandLog_Complete_with_failure_records_reason_for_audit_trail()
    {
        var log = new DeviceCommandLog(Guid.NewGuid(), Guid.NewGuid(), null, "toggle", null, CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);
        var completedAt = DateTimeOffset.UtcNow.AddSeconds(2);

        log.Complete(CommandExecutionStatus.Failed, completedAt, "Device did not respond within timeout.");

        log.Status.Should().Be(CommandExecutionStatus.Failed);
        log.CompletedAtUtc.Should().Be(completedAt);
        log.FailureReason.Should().Be("Device did not respond within timeout.");
    }

    [Fact]
    public void DeviceCommandLog_Complete_with_null_failureReason_clears_reason()
    {
        var log = new DeviceCommandLog(Guid.NewGuid(), Guid.NewGuid(), null, "toggle", null, CommandExecutionStatus.Pending, DateTimeOffset.UtcNow);
        var completedAt = DateTimeOffset.UtcNow.AddSeconds(1);

        log.Complete(CommandExecutionStatus.Succeeded, completedAt, null);

        log.Status.Should().Be(CommandExecutionStatus.Succeeded);
        log.CompletedAtUtc.Should().Be(completedAt);
        log.FailureReason.Should().BeNull();
    }

    [Fact]
    public void DeviceCapability_constructor_rejects_empty_id()
    {
        var action = () => new DeviceCapability(Guid.Empty, Guid.NewGuid(), "state", "State", true, null);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void DeviceCapability_constructor_rejects_empty_deviceId()
    {
        var action = () => new DeviceCapability(Guid.NewGuid(), Guid.Empty, "state", "State", true, null);

        action.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void DeviceCapability_constructor_rejects_blank_capabilityKey()
    {
        var action = () => new DeviceCapability(Guid.NewGuid(), Guid.NewGuid(), "  ", "State", true, null);

        action.Should().Throw<ArgumentException>().WithParameterName("capabilityKey");
    }

    [Fact]
    public void DeviceCapability_constructor_rejects_blank_displayName()
    {
        var action = () => new DeviceCapability(Guid.NewGuid(), Guid.NewGuid(), "state", "  ", true, null);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }

    [Fact]
    public void DeviceCapability_normalizes_whitespace_in_key_and_displayName()
    {
        var cap = new DeviceCapability(Guid.NewGuid(), Guid.NewGuid(), " state_l1 ", " Power State ", true, " W ", "[\"ON\",\"OFF\"]");

        cap.CapabilityKey.Should().Be("state_l1");
        cap.DisplayName.Should().Be("Power State");
        cap.Unit.Should().Be("W");
        cap.IsControllable.Should().BeTrue();
    }

    [Fact]
    public void DeviceCapability_UpdateMetadata_rejects_blank_displayName()
    {
        var cap = new DeviceCapability(Guid.NewGuid(), Guid.NewGuid(), "state", "State", true, null);

        var action = () => cap.UpdateMetadata("  ", true, null);

        action.Should().Throw<ArgumentException>().WithParameterName("displayName");
    }
}
