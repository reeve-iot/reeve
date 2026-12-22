using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222192207_BackgroundWork : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE core.object_storage_migration SET status = 'failed', completed_utc = now(), "
            + "error = 'The update to this version ended the switch. Start it again.' "
            + "WHERE status IN ('snapshotting', 'resnapshotting', 'verifying', 'cutover');");

        migrationBuilder.DropTable(
            name: "integration_events",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "object_storage_migration_objects",
            schema: "core");

        migrationBuilder.AddColumn<Guid>(
            name: "run_id",
            schema: "core",
            table: "object_storage_migration",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddRetentionPolicy(
            tableName: "webhook_invocations",
            schema: "automations",
            dropAfter: "90 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropRetentionPolicy(
            tableName: "webhook_invocations",
            schema: "automations");

        migrationBuilder.DropColumn(
            name: "run_id",
            schema: "core",
            table: "object_storage_migration");

        migrationBuilder.CreateTable(
            name: "integration_events",
            schema: "telemetry",
            columns: table => new
            {
                OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                EventCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                IntegrationKind = table.Column<int>(type: "integer", nullable: true),
                PayloadSummary = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                Severity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_events", x => new { x.OccurredAtUtc, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "object_storage_migration_objects",
            schema: "core",
            columns: table => new
            {
                migration_id = table.Column<Guid>(type: "uuid", nullable: false),
                @namespace = table.Column<string>(name: "namespace", type: "text", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                copied = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                sensitive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                size = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_object_storage_migration_objects", x => new { x.migration_id, x.@namespace, x.key });
                table.ForeignKey(
                    name: "FK_object_storage_migration_objects_object_storage_migration_m~",
                    column: x => x.migration_id,
                    principalSchema: "core",
                    principalTable: "object_storage_migration",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_integration_events_IntegrationKind_OccurredAtUtc",
            schema: "telemetry",
            table: "integration_events",
            columns: new[] { "IntegrationKind", "OccurredAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_integration_events_plugin_instance_id_OccurredAtUtc",
            schema: "telemetry",
            table: "integration_events",
            columns: new[] { "plugin_instance_id", "OccurredAtUtc" });

        migrationBuilder.CreateHypertable(
            tableName: "integration_events",
            timeColumnName: "OccurredAtUtc",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);
    }
}
