using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261215105021_AddPluginPoolApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "application_id",
            schema: "integration",
            table: "plugin_pools",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "protected_token",
            schema: "integration",
            table: "plugin_pools",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_plugin_pools_application_id",
            schema: "integration",
            table: "plugin_pools",
            column: "application_id",
            unique: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_plugin_pools_application_token",
            schema: "integration",
            table: "plugin_pools",
            sql: "(application_id IS NULL) = (protected_token IS NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_plugin_pools_application_id",
            schema: "integration",
            table: "plugin_pools");

        migrationBuilder.DropCheckConstraint(
            name: "ck_plugin_pools_application_token",
            schema: "integration",
            table: "plugin_pools");

        migrationBuilder.DropColumn(
            name: "application_id",
            schema: "integration",
            table: "plugin_pools");

        migrationBuilder.DropColumn(
            name: "protected_token",
            schema: "integration",
            table: "plugin_pools");
    }
}
