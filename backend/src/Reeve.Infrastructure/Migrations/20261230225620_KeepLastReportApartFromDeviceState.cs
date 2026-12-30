using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261230225620_KeepLastReportApartFromDeviceState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "device_last_reports",
            schema: "core",
            columns: table => new
            {
                device_source_id = table.Column<Guid>(type: "uuid", nullable: false),
                captured_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_seen_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                source_observed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                state_version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_last_reports", x => x.device_source_id);
                table.ForeignKey(
                    name: "FK_device_last_reports_device_current_states_device_source_id",
                    column: x => x.device_source_id,
                    principalSchema: "core",
                    principalTable: "device_current_states",
                    principalColumn: "device_source_id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_device_last_reports_device_sources_device_source_id",
                    column: x => x.device_source_id,
                    principalSchema: "core",
                    principalTable: "device_sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql(
            """
            INSERT INTO core.device_last_reports
                (device_source_id, captured_at_utc, last_seen_at_utc, source_observed_at_utc, state_version) SELECT
                device_source_id, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version
            FROM core.device_current_states;
            """);

        migrationBuilder.DropColumn(
            name: "CapturedAtUtc",
            schema: "core",
            table: "device_current_states");

        migrationBuilder.DropColumn(
            name: "LastSeenAtUtc",
            schema: "core",
            table: "device_current_states");

        migrationBuilder.DropColumn(
            name: "source_observed_at_utc",
            schema: "core",
            table: "device_current_states");

        migrationBuilder.DropColumn(
            name: "state_version",
            schema: "core",
            table: "device_current_states");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CapturedAtUtc",
            schema: "core",
            table: "device_current_states",
            type: "timestamp with time zone",
            nullable: false,
            defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastSeenAtUtc",
            schema: "core",
            table: "device_current_states",
            type: "timestamp with time zone",
            nullable: false,
            defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "source_observed_at_utc",
            schema: "core",
            table: "device_current_states",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "state_version",
            schema: "core",
            table: "device_current_states",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.Sql(
            """
            UPDATE core.device_current_states AS state SET
                "CapturedAtUtc" = report.captured_at_utc,
                "LastSeenAtUtc" = report.last_seen_at_utc,
                source_observed_at_utc = report.source_observed_at_utc,
                state_version = report.state_version
            FROM core.device_last_reports AS report
            WHERE report.device_source_id = state.device_source_id;
            """);

        migrationBuilder.DropTable(
            name: "device_last_reports",
            schema: "core");
    }
}
