using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261213090000_AddPluginPoolDefault : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "is_default",
            schema: "integration",
            table: "plugin_pools",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "ux_plugin_pools_single_default",
            schema: "integration",
            table: "plugin_pools",
            column: "is_default",
            unique: true,
            filter: "is_default");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_plugin_pools_single_default",
            schema: "integration",
            table: "plugin_pools");

        migrationBuilder.DropColumn(
            name: "is_default",
            schema: "integration",
            table: "plugin_pools");
    }
}
