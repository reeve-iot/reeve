using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261229201956_DropDeadSchemaAndAddForeignKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX telemetry.\"device_state_events_OccurredAtUtc_idx\";");

        migrationBuilder.Sql("DROP INDEX telemetry.\"device_event_logs_OccurredAtUtc_idx\";");

        migrationBuilder.Sql("DROP INDEX telemetry.\"media_plane_viewer_negotiations_started_at_idx\";");

        migrationBuilder.Sql("DROP INDEX automations.\"webhook_invocations_Timestamp_idx\";");

        migrationBuilder.Sql("DROP INDEX core.\"user_locations_RecordedAtUtc_idx\";");

        migrationBuilder.DropTable(
            name: "refresh_tokens",
            schema: "auth");

        migrationBuilder.DropIndex(
            name: "IX_user_presence_devices_UserId",
            schema: "core",
            table: "user_presence_devices");

        migrationBuilder.DropIndex(
            name: "IX_scheduled_coefficient_rules_TariffVariableId",
            schema: "utility",
            table: "scheduled_coefficient_rules");

        migrationBuilder.DropIndex(
            name: "IX_node_hardware_inventory_NodeName",
            schema: "discovery",
            table: "node_hardware_inventory");

        migrationBuilder.DropIndex(
            name: "IX_geofences_UserId",
            schema: "core",
            table: "geofences");

        migrationBuilder.DropIndex(
            name: "IX_audit_entries_CreatedAtUtc",
            schema: "integration",
            table: "audit_entries");

        migrationBuilder.DropColumn(
            name: "FailedLoginAttempts",
            schema: "auth",
            table: "users");

        migrationBuilder.DropColumn(
            name: "LastFailedLoginAt",
            schema: "auth",
            table: "users");

        migrationBuilder.DropColumn(
            name: "LockoutUntil",
            schema: "auth",
            table: "users");

        migrationBuilder.DropColumn(
            name: "SignatureStatus",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.DropColumn(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.Sql(
            """
            DELETE FROM core.merge_suggestions AS s
            WHERE NOT EXISTS (SELECT 1 FROM core.logical_devices AS d WHERE d."Id" = s."LeftLogicalDeviceId")
               OR NOT EXISTS (SELECT 1 FROM core.logical_devices AS d WHERE d."Id" = s."RightLogicalDeviceId");
            """);

        migrationBuilder.Sql(
            """
            DELETE FROM dashboard.user_dashboards AS b
            WHERE NOT EXISTS (SELECT 1 FROM auth.users AS u WHERE u."Id" = b."UserId");
            """);

        migrationBuilder.CreateIndex(
            name: "IX_merge_suggestions_RightLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions",
            column: "RightLogicalDeviceId");

        migrationBuilder.AddForeignKey(
            name: "FK_merge_suggestions_logical_devices_LeftLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions",
            column: "LeftLogicalDeviceId",
            principalSchema: "core",
            principalTable: "logical_devices",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
            name: "FK_merge_suggestions_logical_devices_RightLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions",
            column: "RightLogicalDeviceId",
            principalSchema: "core",
            principalTable: "logical_devices",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
            name: "FK_user_dashboards_users_UserId",
            schema: "dashboard",
            table: "user_dashboards",
            column: "UserId",
            principalSchema: "auth",
            principalTable: "users",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_merge_suggestions_logical_devices_LeftLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions");

        migrationBuilder.DropForeignKey(
            name: "FK_merge_suggestions_logical_devices_RightLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions");

        migrationBuilder.DropForeignKey(
            name: "FK_user_dashboards_users_UserId",
            schema: "dashboard",
            table: "user_dashboards");

        migrationBuilder.DropIndex(
            name: "IX_merge_suggestions_RightLogicalDeviceId",
            schema: "core",
            table: "merge_suggestions");

        migrationBuilder.AddColumn<int>(
            name: "FailedLoginAttempts",
            schema: "auth",
            table: "users",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastFailedLoginAt",
            schema: "auth",
            table: "users",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LockoutUntil",
            schema: "auth",
            table: "users",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SignatureStatus",
            schema: "integration",
            table: "plugin_instances",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_instances",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "refresh_tokens",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ReplacedByTokenId = table.Column<Guid>(type: "uuid", nullable: true),
                RevocationReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                TokenFamilyId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_refresh_tokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_refresh_tokens_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.UpdateData(
            schema: "integration",
            table: "plugin_instances",
            keyColumn: "Id",
            keyValue: new Guid("5751e300-0000-4000-8000-000000000001"),
            column: "VerifyingPublicKeyMlDsa65",
            value: null);

        migrationBuilder.CreateIndex(
            name: "IX_user_presence_devices_UserId",
            schema: "core",
            table: "user_presence_devices",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_scheduled_coefficient_rules_TariffVariableId",
            schema: "utility",
            table: "scheduled_coefficient_rules",
            column: "TariffVariableId");

        migrationBuilder.CreateIndex(
            name: "IX_node_hardware_inventory_NodeName",
            schema: "discovery",
            table: "node_hardware_inventory",
            column: "NodeName");

        migrationBuilder.CreateIndex(
            name: "IX_geofences_UserId",
            schema: "core",
            table: "geofences",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_audit_entries_CreatedAtUtc",
            schema: "integration",
            table: "audit_entries",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_refresh_tokens_TokenHash",
            schema: "auth",
            table: "refresh_tokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_refresh_tokens_UserId_TokenFamilyId",
            schema: "auth",
            table: "refresh_tokens",
            columns: new[] { "UserId", "TokenFamilyId" });

        migrationBuilder.Sql(
            "CREATE INDEX \"user_locations_RecordedAtUtc_idx\" ON core.user_locations (\"RecordedAtUtc\" DESC);");

        migrationBuilder.Sql(
            "CREATE INDEX \"webhook_invocations_Timestamp_idx\" ON automations.webhook_invocations (\"Timestamp\" DESC);");

        migrationBuilder.Sql(
            "CREATE INDEX \"media_plane_viewer_negotiations_started_at_idx\" ON telemetry.media_plane_viewer_negotiations (\"started_at\" DESC);");

        migrationBuilder.Sql(
            "CREATE INDEX \"device_event_logs_OccurredAtUtc_idx\" ON telemetry.device_event_logs (\"OccurredAtUtc\" DESC);");

        migrationBuilder.Sql(
            "CREATE INDEX \"device_state_events_OccurredAtUtc_idx\" ON telemetry.device_state_events (\"OccurredAtUtc\" DESC);");
    }
}
