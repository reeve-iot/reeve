using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222153845_AddPluginCacheEntries : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "plugin_cache_entries",
            schema: "integration",
            columns: table => new
            {
                instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                value = table.Column<string>(type: "text", nullable: false),
                expires_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_cache_entries", x => new { x.instance_id, x.key });
            });

        migrationBuilder.CreateIndex(
            name: "IX_plugin_cache_entries_expires_at_utc",
            schema: "integration",
            table: "plugin_cache_entries",
            column: "expires_at_utc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "plugin_cache_entries",
            schema: "integration");
    }
}
