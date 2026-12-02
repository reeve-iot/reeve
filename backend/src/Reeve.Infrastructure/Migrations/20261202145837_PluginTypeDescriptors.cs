using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261202145837_PluginTypeDescriptors : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "plugin_type_descriptors",
            schema: "integration",
            columns: table => new
            {
                pool_id = table.Column<string>(type: "text", nullable: false),
                plugin_type_id = table.Column<string>(type: "text", nullable: false),
                assembly_sha256 = table.Column<string>(type: "text", nullable: false),
                build = table.Column<string>(type: "text", nullable: false),
                descriptor = table.Column<string>(type: "jsonb", nullable: false),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_type_descriptors", x => new { x.pool_id, x.plugin_type_id, x.assembly_sha256, x.build });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "plugin_type_descriptors",
            schema: "integration");
    }
}
