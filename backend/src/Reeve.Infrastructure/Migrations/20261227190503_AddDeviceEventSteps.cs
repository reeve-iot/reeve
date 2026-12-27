using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261227190503_AddDeviceEventSteps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Steps",
            schema: "telemetry",
            table: "device_event_logs",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_device_event_logs_device_presses",
            schema: "telemetry",
            table: "device_event_logs",
            columns: new[] { "logical_device_id", "OccurredAtUtc" },
            descending: new[] { false, true },
            filter: "\"EventType\" <> 'dial.rotated'");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_device_event_logs_device_presses",
            schema: "telemetry",
            table: "device_event_logs");

        migrationBuilder.DropColumn(
            name: "Steps",
            schema: "telemetry",
            table: "device_event_logs");
    }
}
