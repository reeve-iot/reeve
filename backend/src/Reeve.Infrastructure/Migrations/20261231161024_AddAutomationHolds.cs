using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261231161024_AddAutomationHolds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "automation_holds",
            schema: "automation",
            columns: table => new
            {
                automation_id = table.Column<Guid>(type: "uuid", nullable: false),
                reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                detail = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                placed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                inputs_baseline_json = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_automation_holds", x => new { x.automation_id, x.reason });
                table.ForeignKey(
                    name: "FK_automation_holds_automations_automation_id",
                    column: x => x.automation_id,
                    principalSchema: "automation",
                    principalTable: "automations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "automation_holds",
            schema: "automation");
    }
}
