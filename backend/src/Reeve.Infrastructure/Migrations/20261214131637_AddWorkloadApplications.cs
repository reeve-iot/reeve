using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261214131637_AddWorkloadApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "workload_application_releases",
            schema: "core",
            columns: table => new
            {
                type_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                version = table.Column<string>(type: "text", nullable: false),
                deployment_json = table.Column<string>(type: "text", nullable: false),
                recorded_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_application_releases", x => new { x.type_id, x.version });
            });

        migrationBuilder.CreateTable(
            name: "workload_applications",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                type_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                consented_profile_json = table.Column<string>(type: "jsonb", nullable: false),
                deployed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_applications", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_workload_applications_type_id",
            schema: "core",
            table: "workload_applications",
            column: "type_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "workload_application_releases",
            schema: "core");

        migrationBuilder.DropTable(
            name: "workload_applications",
            schema: "core");
    }
}
