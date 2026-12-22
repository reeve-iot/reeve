using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222112235_DropBootStateAndRetireSafeMode : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "boot_state",
            schema: "bootstrap");

        migrationBuilder.Sql("DROP TABLE IF EXISTS bootstrap.replica_boot_state;");

        migrationBuilder.Sql(
            "UPDATE core.alerts SET state = 'Resolved', active = false, resolved_at_utc = now() "
            + "WHERE kind IN ('cluster.safe_mode', 'cluster.start_refused', 'cluster.boot_failing', 'cluster.replica_id_conflict') "
            + "AND state = 'Open';");

        migrationBuilder.Sql(
            """
            DO $$
            BEGIN
                IF to_regclass('reeve_cluster.cluster') IS NOT NULL THEN
                    UPDATE reeve_cluster.cluster SET version_floor = '1.6.0-0'
                    WHERE version_floor IS NULL OR version_floor NOT LIKE '1.6.%';
                END IF;
            END $$;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "bootstrap");

        migrationBuilder.CreateTable(
            name: "boot_state",
            schema: "bootstrap",
            columns: table => new
            {
                Singleton = table.Column<bool>(type: "boolean", nullable: false),
                ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                LastFailureReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                LastFailureUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSuccessfulBootUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_boot_state", x => x.Singleton);
                table.CheckConstraint("CK_boot_state_singleton", "\"Singleton\" = true");
            });

        migrationBuilder.InsertData(
            schema: "bootstrap",
            table: "boot_state",
            columns: new[] { "Singleton", "LastFailureReason", "LastFailureUtc", "LastSuccessfulBootUtc" },
            values: new object[] { true, null, null, null });
    }
}
