using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270102105151_LetCloudExposureOutliveItsPluginInstance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_device_cloud_exposure_plugin_instances_plugin_instance_id",
            schema: "integration",
            table: "device_cloud_exposure");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddForeignKey(
            name: "FK_device_cloud_exposure_plugin_instances_plugin_instance_id",
            schema: "integration",
            table: "device_cloud_exposure",
            column: "plugin_instance_id",
            principalSchema: "integration",
            principalTable: "plugin_instances",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }
}
