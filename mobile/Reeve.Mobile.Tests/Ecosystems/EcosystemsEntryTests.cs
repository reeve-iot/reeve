using System.Runtime.CompilerServices;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Services.Ecosystems;

namespace Reeve.Mobile.Tests;

public sealed class EcosystemsEntryTests
{
    private static CurrentUserResponse User(
        IReadOnlyCollection<string> permissions,
        ClientFeatureFlags? features = null,
        IReadOnlyCollection<string>? roles = null) =>
        new(
            Guid.NewGuid(),
            "casey",
            "Casey",
            "casey@example.test",
            false,
            roles ?? [],
            permissions,
            features);

    [Fact]
    public void Available_when_the_user_holds_the_permission_and_the_deployment_advertises_the_bridge()
    {
        var state = EcosystemsEntry.Derive(
            User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(true)));

        state.Should().Be(EcosystemsEntryState.Available);
        EcosystemsEntry.ShowsRow(state).Should().BeTrue();
    }

    [Fact]
    public void NoPermission_when_the_permission_code_is_absent_even_though_the_bridge_is_deployed()
    {
        var state = EcosystemsEntry.Derive(
            User([MobilePermissions.UsersManage], new ClientFeatureFlags(true)));

        state.Should().Be(EcosystemsEntryState.NoPermission);
        EcosystemsEntry.ShowsRow(state).Should().BeFalse();
    }

    [Fact]
    public void NotDeployed_when_the_deployment_flag_is_present_and_false()
    {
        var state = EcosystemsEntry.Derive(
            User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(false)));

        state.Should().Be(EcosystemsEntryState.NotDeployed);
        EcosystemsEntry.ShowsRow(state).Should().BeFalse();
    }

    [Fact]
    public void Unknown_when_the_permission_is_held_but_the_deployment_sent_no_feature_flags()
    {
        var state = EcosystemsEntry.Derive(User([MobilePermissions.IntegrationsManage], features: null));

        state.Should().Be(EcosystemsEntryState.Unknown);
    }

    [Fact]
    public void A_null_Permissions_collection_fails_CLOSED_and_hides_the_row()
    {
        var user = User(null!, new ClientFeatureFlags(true));

        var state = EcosystemsEntry.Derive(user);

        state.Should().Be(EcosystemsEntryState.NoPermission);
        EcosystemsEntry.ShowsRow(state).Should().BeFalse(
            "an unknown permission set must fail closed — the deployment flag being true does not grant anything");
    }

    [Fact]
    public void An_empty_Permissions_collection_fails_CLOSED()
    {
        EcosystemsEntry.Derive(User([], new ClientFeatureFlags(true)))
            .Should().Be(EcosystemsEntryState.NoPermission);
    }

    [Fact]
    public void A_null_user_fails_CLOSED()
    {
        EcosystemsEntry.Derive(null).Should().Be(EcosystemsEntryState.NoPermission);
        EcosystemsEntry.ShowsRow((CurrentUserResponse?)null).Should().BeFalse();
    }

    [Fact]
    public void An_OLDER_servers_payload_omits_the_capability_flags_entirely_and_that_is_Unknown_not_a_no()
    {
        var user = DeserializeCurrentUser(
            """
            {
              "id": "6f1b0f9a-6d9d-4d2f-9a4f-1f4d2b7c8e01",
              "userName": "casey",
              "displayName": "Casey",
              "email": "casey@example.test",
              "mustChangePassword": false,
              "roles": ["Administrator"],
              "permissions": ["integrations.manage"]
            }
            """);

        user.Features.Should().BeNull("the older server's payload has no capability-flags key at all");

        var state = EcosystemsEntry.Derive(user);

        state.Should().Be(EcosystemsEntryState.Unknown);
        state.Should().NotBe(EcosystemsEntryState.NotDeployed,
            "absent is 'unknown', never 'no' — the opposite lie");
        EcosystemsEntry.ShowsRow(state).Should().BeTrue();
        EcosystemsEntry.ShowsRow(user).Should().BeTrue();
    }

    [Fact]
    public void A_CURRENT_servers_payload_always_carries_the_flag_so_false_really_is_an_authoritative_no()
    {
        var offPayload = DeserializeCurrentUser(
            """
            {
              "id": "6f1b0f9a-6d9d-4d2f-9a4f-1f4d2b7c8e02",
              "userName": "casey",
              "displayName": "Casey",
              "email": "casey@example.test",
              "mustChangePassword": false,
              "roles": ["Administrator"],
              "permissions": ["integrations.manage"],
              "features": { "matterBridge": false }
            }
            """);

        offPayload.Features.Should().NotBeNull(
            "the current server never omits the capability flags — that is what makes false authoritative");
        EcosystemsEntry.Derive(offPayload).Should().Be(EcosystemsEntryState.NotDeployed);
        EcosystemsEntry.ShowsRow(offPayload).Should().BeFalse();

        var onPayload = DeserializeCurrentUser(
            """
            {
              "id": "6f1b0f9a-6d9d-4d2f-9a4f-1f4d2b7c8e03",
              "userName": "casey",
              "displayName": "Casey",
              "email": "casey@example.test",
              "mustChangePassword": false,
              "roles": ["Administrator"],
              "permissions": ["integrations.manage"],
              "features": { "matterBridge": true }
            }
            """);

        EcosystemsEntry.Derive(onPayload).Should().Be(EcosystemsEntryState.Available);
        EcosystemsEntry.ShowsRow(onPayload).Should().BeTrue();
    }

    private static CurrentUserResponse DeserializeCurrentUser(string json) =>
        JsonSerializer.Deserialize<CurrentUserResponse>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidOperationException("The current-user payload fixture failed to deserialize.");

    [Fact]
    public void A_role_NAMED_administrator_without_the_permission_code_is_still_hidden()
    {
        var state = EcosystemsEntry.Derive(
            User([], new ClientFeatureFlags(true), roles: ["Administrator", "Owner"]));

        state.Should().Be(EcosystemsEntryState.NoPermission);
    }

    [Fact]
    public void A_custom_role_that_WAS_granted_the_permission_code_is_shown()
    {
        var state = EcosystemsEntry.Derive(
            User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(true), roles: ["House sitter"]));

        state.Should().Be(EcosystemsEntryState.Available);
    }

    [Fact]
    public void The_permission_match_is_case_sensitive_and_exact()
    {
        EcosystemsEntry.Derive(User(["Integrations.Manage"], new ClientFeatureFlags(true)))
            .Should().Be(EcosystemsEntryState.NoPermission);
        EcosystemsEntry.Derive(User(["integrations.manage.read"], new ClientFeatureFlags(true)))
            .Should().Be(EcosystemsEntryState.NoPermission);
    }
}
