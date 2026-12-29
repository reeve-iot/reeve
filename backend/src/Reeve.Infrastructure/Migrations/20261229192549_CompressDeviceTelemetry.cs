using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261229192549_CompressDeviceTelemetry : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX telemetry.\"device_telemetry_RecordedAtUtc_idx\";");

        migrationBuilder.AlterHypertable(
            tableName: "device_telemetry",
            schema: "telemetry",
            timeColumnName: "RecordedAtUtc",
            chunkTimeInterval: "7 days",
            enableCompression: true,
            compressionSegmentBy: ["logical_device_id", "MetricName"],
            compressionOrderBy: ["RecordedAtUtc ASC", "Id ASC"],
            oldTimeColumnName: "RecordedAtUtc",
            oldChunkTimeInterval: "7 days");

        migrationBuilder.AddCompressionPolicy(
            tableName: "device_telemetry",
            schema: "telemetry",
            after: "14 days");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCompressionPolicy(
            tableName: "device_telemetry",
            schema: "telemetry");

        migrationBuilder.AlterHypertable(
            tableName: "device_telemetry",
            schema: "telemetry",
            timeColumnName: "RecordedAtUtc",
            chunkTimeInterval: "7 days",
            oldTimeColumnName: "RecordedAtUtc",
            oldChunkTimeInterval: "7 days",
            oldEnableCompression: true,
            oldCompressionSegmentBy: ["logical_device_id", "MetricName"],
            oldCompressionOrderBy: ["RecordedAtUtc ASC", "Id ASC"]);

        migrationBuilder.Sql(
            "CREATE INDEX \"device_telemetry_RecordedAtUtc_idx\" ON telemetry.device_telemetry (\"RecordedAtUtc\" DESC);");
    }
}
