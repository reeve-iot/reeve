using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222133329_AddPluginOperations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // CONTRACT (expand 1.6.0): full stop, builds one release back read the tables and the column this drops
        migrationBuilder.DropTable(
            name: "plugin_roll_turns",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_uninstall_tombstones",
            schema: "core");

        migrationBuilder.DropColumn(
            name: "deletion_holder",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.CreateTable(
            name: "plugin_operations",
            schema: "integration",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                plugin_type_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                repository_id = table.Column<Guid>(type: "uuid", nullable: true),
                kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                from_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                to_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                phase = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                reason_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                replica_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                started_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                changed_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                finished_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                workload_update_intent_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_operations", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_plugin_operations_type_started",
            schema: "integration",
            table: "plugin_operations",
            columns: new[] { "plugin_type_id", "started_utc" });

        migrationBuilder.CreateIndex(
            name: "ux_plugin_operations_open_type",
            schema: "integration",
            table: "plugin_operations",
            column: "plugin_type_id",
            unique: true,
            filter: "finished_utc IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "plugin_operations",
            schema: "integration");

        migrationBuilder.AddColumn<string>(
            name: "deletion_holder",
            schema: "integration",
            table: "plugin_instances",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "plugin_roll_turns",
            schema: "integration",
            columns: table => new
            {
                plugin_type_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                acknowledged = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                claimed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                given_up_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                given_up_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                halt_id = table.Column<Guid>(type: "uuid", nullable: true),
                halted_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                halted_faults = table.Column<string>(type: "jsonb", nullable: true),
                halted_reason = table.Column<string>(type: "text", nullable: true),
                halted_replica_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                interrupted_turns = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                outcome_reason = table.Column<string>(type: "text", nullable: true),
                released_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                replica_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                retried_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                retried_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                target_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                turn_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_roll_turns", x => x.plugin_type_id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_uninstall_tombstones",
            schema: "core",
            columns: table => new
            {
                type_id = table.Column<string>(type: "text", nullable: false),
                uninstalled_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_uninstall_tombstones", x => x.type_id);
            });

        migrationBuilder.UpdateData(
            schema: "integration",
            table: "plugin_instances",
            keyColumn: "Id",
            keyValue: new Guid("5751e300-0000-4000-8000-000000000001"),
            column: "deletion_holder",
            value: null);
    }
}
