using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261208212336_AddPluginPools : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "plugin_pools",
            schema: "integration",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                token_hash = table.Column<string>(type: "text", nullable: false),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_pools", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_pool_assignments",
            schema: "integration",
            columns: table => new
            {
                plugin_type_id = table.Column<string>(type: "text", nullable: false),
                pool_id = table.Column<string>(type: "text", nullable: false),
                assigned_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_pool_assignments", x => x.plugin_type_id);
                table.ForeignKey(
                    name: "FK_plugin_pool_assignments_plugin_pools_pool_id",
                    column: x => x.pool_id,
                    principalSchema: "integration",
                    principalTable: "plugin_pools",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_plugin_pool_assignments_pool_id",
            schema: "integration",
            table: "plugin_pool_assignments",
            column: "pool_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "plugin_pool_assignments",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_pools",
            schema: "integration");
    }
}
