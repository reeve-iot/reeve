using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261224211423_DropDeviceModelJobLease : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "claimed_by",
            schema: "core",
            table: "device_model_jobs");

        migrationBuilder.DropColumn(
            name: "lease_until",
            schema: "core",
            table: "device_model_jobs");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "claimed_by",
            schema: "core",
            table: "device_model_jobs",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "lease_until",
            schema: "core",
            table: "device_model_jobs",
            type: "timestamp with time zone",
            nullable: true);
    }
}
