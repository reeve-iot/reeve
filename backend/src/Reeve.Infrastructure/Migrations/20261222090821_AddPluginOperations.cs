using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222090821_AddPluginOperations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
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
    }
}
