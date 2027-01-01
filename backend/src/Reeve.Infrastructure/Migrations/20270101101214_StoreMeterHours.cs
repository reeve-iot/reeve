using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270101101214_StoreMeterHours : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "meter_hours",
            schema: "utility",
            columns: table => new
            {
                MeterId = table.Column<Guid>(type: "uuid", nullable: false),
                HourUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Use = table.Column<double>(type: "double precision", nullable: false),
                Marks = table.Column<short>(type: "smallint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_meter_hours", x => new { x.MeterId, x.HourUtc });
                table.ForeignKey(
                    name: "FK_meter_hours_utility_meters_MeterId",
                    column: x => x.MeterId,
                    principalSchema: "utility",
                    principalTable: "utility_meters",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "meter_ledgers",
            schema: "utility",
            columns: table => new
            {
                MeterId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceProperty = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                MeasurementKind = table.Column<int>(type: "integer", nullable: false),
                ClosedUntilUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastReadingAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastValue = table.Column<double>(type: "double precision", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_meter_ledgers", x => x.MeterId);
                table.ForeignKey(
                    name: "FK_meter_ledgers_utility_meters_MeterId",
                    column: x => x.MeterId,
                    principalSchema: "utility",
                    principalTable: "utility_meters",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateHypertable(
            tableName: "meter_hours",
            timeColumnName: "HourUtc",
            schema: "utility",
            chunkTimeInterval: "90 days");

        migrationBuilder.AddRetentionPolicy(
            tableName: "meter_hours",
            schema: "utility",
            dropAfter: "1825 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropRetentionPolicy(
            tableName: "meter_hours",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "meter_hours",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "meter_ledgers",
            schema: "utility");
    }
}
