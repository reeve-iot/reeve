using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261214053221_AddPluginPoolDefaultAndRequiredProcesses : Migration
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

        migrationBuilder.AddColumn<int>(
            name: "required_processes",
            schema: "integration",
            table: "plugin_pools",
            type: "integer",
            nullable: false,
            defaultValue: 1);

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

        migrationBuilder.DropColumn(
            name: "required_processes",
            schema: "integration",
            table: "plugin_pools");
    }
}
