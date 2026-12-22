using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222154537_AddTriggerMarks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "trigger_marks",
            schema: "automations",
            columns: table => new
            {
                trigger_id = table.Column<Guid>(type: "uuid", nullable: false),
                subject = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_trigger_marks", x => new { x.trigger_id, x.subject });
                table.ForeignKey(
                    name: "FK_trigger_marks_automation_triggers_trigger_id",
                    column: x => x.trigger_id,
                    principalSchema: "automation",
                    principalTable: "automation_triggers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql("""
            INSERT INTO automations.trigger_marks (trigger_id, subject, at_utc) SELECT "Id", '', now()
            FROM automation.automation_triggers
            WHERE lower("TriggerTypeId") IN ('cron', 'sun');
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "trigger_marks",
            schema: "automations");
    }
}
