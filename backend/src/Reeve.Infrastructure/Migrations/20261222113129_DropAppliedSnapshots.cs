using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222113129_DropAppliedSnapshots : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // CONTRACT (expand 1.6.0): full stop, builds one release back read the tables this drops
        migrationBuilder.DropTable(
            name: "applied_snapshot_heads",
            schema: "core");

        migrationBuilder.DropTable(
            name: "applied_snapshot_versions",
            schema: "core");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "applied_snapshot_heads",
            schema: "core",
            columns: table => new
            {
                feature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                active_version = table.Column<int>(type: "integer", nullable: true),
                effects_done_version = table.Column<int>(type: "integer", nullable: true),
                effects_error = table.Column<string>(type: "text", nullable: true),
                effects_failing_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                pending_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                pending_reason = table.Column<string>(type: "text", nullable: true),
                pending_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                pending_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                released_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                released_by = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_applied_snapshot_heads", x => x.feature);
            });

        migrationBuilder.CreateTable(
            name: "applied_snapshot_versions",
            schema: "core",
            columns: table => new
            {
                feature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                superseded_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_applied_snapshot_versions", x => new { x.feature, x.version });
            });

        migrationBuilder.CreateIndex(
            name: "ix_applied_snapshot_versions_superseded_at_utc",
            schema: "core",
            table: "applied_snapshot_versions",
            column: "superseded_at_utc");
    }
}
