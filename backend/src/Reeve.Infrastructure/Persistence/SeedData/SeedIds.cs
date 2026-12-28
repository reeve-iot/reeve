using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Persistence.SeedData;

public static class SeedIds
{
    public static readonly Guid HomeId = Guid.Parse("7f08c0fd-19e7-4674-8fb8-7a261f4fb250");
    public static readonly Guid PermissionRoomsViewId = Guid.Parse("d8242203-af74-4bff-b94d-28dab245341a");
    public static readonly Guid PermissionRoomsManageId = Guid.Parse("b1b62dc1-a666-49c0-b4eb-8f987ec921bb");
    public static readonly Guid PermissionDevicesViewId = Guid.Parse("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95");
    public static readonly Guid PermissionDevicesControlId = Guid.Parse("27523570-e1d4-4e41-a514-eb552230c4aa");
    public static readonly Guid PermissionDevicesManageId = Guid.Parse("26cf5fbb-8e73-4b13-9b63-2e4c9878d33d");
    public static readonly Guid PermissionUsersManageId = Guid.Parse("78400efc-d54d-469a-af53-a09fe8f76c18");
    public static readonly Guid PermissionRolesManageId = Guid.Parse("b9615f65-70b6-4899-bb5b-e2fcf2dd878e");
    public static readonly Guid PermissionPermissionsViewId = Guid.Parse("530f9395-e346-465b-9747-9e6da27b5cae");
    public static readonly Guid PermissionIntegrationsManageId = Guid.Parse("1dbf2488-5bf7-48ea-90b6-738cae53e5b8");
    public static readonly Guid PermissionSecretsBindId = Guid.Parse("bf010002-0000-4000-8000-000000000001");
    public static readonly Guid PermissionIntegrationsReadId = Guid.Parse("9a44a16a-6a3a-4cd0-8c83-7e5fb7c20cf5");
    public static readonly Guid PermissionAuditViewId = Guid.Parse("f5ed3182-97af-4a2d-9f64-eb22f628547f");
    public static readonly Guid AdministratorRoleId = Role.AdministratorId;
    public static readonly Guid HouseholdMemberRoleId = Guid.Parse("0c8ca74a-5230-47d4-9e4a-71f396f3fe40");
    public static readonly Guid Zigbee2MqttIntegrationStatusId = Guid.Parse("6d72443d-45d0-45cf-a913-329e11e04f96");
    public static readonly Guid OidcIntegrationStatusId = Guid.Parse("8e7f0169-5b74-41b1-88b5-b3a2716a8b87");
    public static readonly Guid MatterBridgeIntegrationStatusId = Guid.Parse("a1b2c3d4-0003-4ed9-a825-000000000003");
    public static readonly Guid PermissionAutomationsManageId = Guid.Parse("a2c3d4e5-f6a7-48b9-0123-456789abcdef");
    public static readonly Guid PermissionScenesManageId = Guid.Parse("b3d4e5f6-a7b8-49c0-1234-567890abcdef");
    public static readonly Guid PermissionHomeManageId = Guid.Parse("c4e5f6a7-b8c9-40d1-2345-678901abcdef");
    public static readonly Guid PermissionUtilityViewId = Guid.Parse("d5f6a7b8-c9d0-40e1-b234-678901abcdef");
    public static readonly Guid PermissionUtilityManageId = Guid.Parse("e6f7a8b9-d0e1-41f2-c345-789012abcdef");
    public static readonly Guid PermissionDashboardsViewId = Guid.Parse("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0");
    public static readonly Guid PermissionDashboardsEditId = Guid.Parse("f6a7b8c9-d0e1-41f2-b3c4-d5e6f7a8b9c0");
    public static readonly Guid PermissionDashboardsManageId = Guid.Parse("b6c7d8e9-f0a1-42f3-b4c5-d6e7f8a9b0c1");
    public static readonly Guid PermissionNotificationsSendId = Guid.Parse("c7d8e9fa-a1b2-43f4-c5d6-e7f8a9b0c1d2");
    public static readonly Guid PermissionBlueprintsRepositoriesManageId = Guid.Parse("d8e9faab-b2c3-44f5-d6e7-f8a9b0c1d2e3");
    public static readonly Guid PermissionBlueprintsInstallId = Guid.Parse("e9faabbc-c3d4-45f6-e7f8-a9b0c1d2e3f4");
    public static readonly Guid PermissionWidgetsRepositoriesManageId = Guid.Parse("1f2e3d4c-5b6a-4789-8abc-def012345678");
    public static readonly Guid PermissionWidgetsInstallId = Guid.Parse("2f3e4d5c-6b7a-4890-9abc-ef0123456789");

    public static readonly Guid PermissionGeofencesManageId = Guid.Parse("6e0f1c2d-8a3b-4c5d-9e6f-0a1b2c3d4e5f");
    public static readonly Guid PermissionGeofencesViewId = Guid.Parse("7a1b2c3d-9e4f-4a6b-8c5d-1e2f3a4b5c6d");
    public static readonly Guid PermissionWorkflowsScriptingId = Guid.Parse("bf010001-0000-4000-8000-000000000001");
    public static readonly Guid ReadOnlyViewerRoleId = Guid.Parse("d8e9fabc-b2c3-44f5-d6e7-f8a9b0c1d2e3");
    public static readonly Guid FamilyMemberRoleId = Guid.Parse("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4");
    public static readonly Guid PowerUserRoleId = Guid.Parse("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5");
    public static readonly Guid GuestRoleId = Guid.Parse("0accddff-e5f6-47f8-a9b0-c1d2e3f4a5b6");
    public static readonly Guid SystemPluginInstanceId = Guid.Parse("5751e300-0000-4000-8000-000000000001");
    public const string SystemPluginTypeId = "system";
    public const string OfficialIndexUrl = "https://raw.githubusercontent.com/reeve-iot/reeve-index/main/index.json";
    public const string OfficialPublisherPublicKeyMlDsa65 = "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";
    public const string OfficialPublisherSignedBy = "reeve";
    public static readonly Guid OfficialPublisherTrustedKeyId = Guid.Parse("0ff1c1a1-0000-4000-8000-000000000002");
    public static readonly Guid HostBuildTrusterId = Guid.Parse("0ff1c1a1-0000-4000-8000-0000000000b1");
    public static readonly DateTimeOffset OfficialPublisherTrustedAtUtc = new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
    public static readonly Guid PermissionHelpersManageId = Guid.Parse("6a7b8c9d-0e1f-4234-def0-1234567890ab");
    public static readonly Guid PermissionWorkloadsApproveId = Guid.Parse("d10a0001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionDevicesOnboardId = Guid.Parse("0b0a2d01-0000-4000-8000-000000000001");
    public static readonly Guid PermissionEgressViewId = Guid.Parse("e6a55001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionEgressManageId = Guid.Parse("e6a55002-0000-4000-8000-000000000001");
    public static readonly Guid PermissionCamerasMediaViewId = Guid.Parse("cae5a001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionCamerasMediaManageId = Guid.Parse("cae5a002-0000-4000-8000-000000000001");
    public static readonly Guid PermissionBabyMonitorManageId = Guid.Parse("babe0001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionIntegrationsViewId = Guid.Parse("16e90001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionScenesControlId = Guid.Parse("5ce4e001-0000-4000-8000-000000000001");
    public static readonly Guid PermissionLocationsViewId = Guid.Parse("10c47100-0000-4000-8000-000000000001");
}
