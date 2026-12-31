using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class AddAutomationHolds : Migration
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

        migrationBuilder.Sql("""
            INSERT INTO automation.automation_holds (automation_id, reason, detail, placed_at, inputs_baseline_json) SELECT a."Id", 'device model',
                CASE WHEN a."DisabledReason" = 'device model' THEN a."DisabledDetail" END,
                COALESCE(a."ModelDisabledAtUtc", a."UpdatedAtUtc"), NULL
            FROM automation.automations AS a
            WHERE NOT a."IsEnabled" AND (a."ModelDisabledAtUtc" IS NOT NULL OR a."DisabledReason" = 'device model');

            INSERT INTO automation.automation_holds (automation_id, reason, detail, placed_at, inputs_baseline_json) SELECT a."Id", a."DisabledReason",
                a."DisabledDetail", a."UpdatedAtUtc",
                CASE WHEN a."DisabledReason" = 'workflow inputs changed' THEN a."InputsBaselineJson" END
            FROM automation.automations AS a
            WHERE NOT a."IsEnabled" AND a."DisabledReason" IN ('device removed', 'workflow inputs changed');

            UPDATE automation.automations SET "IsEnabled" = TRUE
            WHERE NOT "IsEnabled" AND ("DisabledReason" IN ('device removed', 'workflow inputs changed')
                OR ("DisabledReason" = 'device model' AND "ModelResumeEligible"));
            """);

        migrationBuilder.DropColumn(
            name: "DisabledDetail",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropColumn(
            name: "DisabledReason",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropColumn(
            name: "EnabledBeforeModelDisable",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropColumn(
            name: "InputsBaselineJson",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropColumn(
            name: "ModelDisabledAtUtc",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropColumn(
            name: "ModelResumeEligible",
            schema: "automation",
            table: "automations");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DisabledDetail",
            schema: "automation",
            table: "automations",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DisabledReason",
            schema: "automation",
            table: "automations",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "EnabledBeforeModelDisable",
            schema: "automation",
            table: "automations",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "InputsBaselineJson",
            schema: "automation",
            table: "automations",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ModelDisabledAtUtc",
            schema: "automation",
            table: "automations",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ModelResumeEligible",
            schema: "automation",
            table: "automations",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE automation.automations AS a SET
                "ModelDisabledAtUtc" = h.placed_at,
                "ModelResumeEligible" = a."IsEnabled" AND NOT EXISTS (
                    SELECT 1 FROM automation.automation_holds AS o WHERE o.automation_id = a."Id" AND o.reason <> 'device model'),
                "EnabledBeforeModelDisable" = a."IsEnabled" AND NOT EXISTS (
                    SELECT 1 FROM automation.automation_holds AS o WHERE o.automation_id = a."Id" AND o.reason <> 'device model')
            FROM automation.automation_holds AS h
            WHERE h.automation_id = a."Id" AND h.reason = 'device model';

            UPDATE automation.automations AS a SET "DisabledReason" = f.reason, "DisabledDetail" = f.detail
            FROM (
                SELECT DISTINCT ON (automation_id) automation_id, reason, detail
                FROM automation.automation_holds
                ORDER BY automation_id,
                    CASE reason WHEN 'device removed' THEN 0 WHEN 'workflow inputs changed' THEN 1 ELSE 2 END) AS f
            WHERE f.automation_id = a."Id" AND (a."IsEnabled" OR f.reason <> 'device model' OR f.detail IS NOT NULL);

            UPDATE automation.automations AS a SET "InputsBaselineJson" = h.inputs_baseline_json
            FROM automation.automation_holds AS h
            WHERE h.automation_id = a."Id" AND h.reason = 'workflow inputs changed';

            UPDATE automation.automations AS a SET "IsEnabled" = FALSE
            WHERE a."IsEnabled" AND EXISTS (SELECT 1 FROM automation.automation_holds AS h WHERE h.automation_id = a."Id");
            """);

        migrationBuilder.DropTable(
            name: "automation_holds",
            schema: "automation");
    }
}
