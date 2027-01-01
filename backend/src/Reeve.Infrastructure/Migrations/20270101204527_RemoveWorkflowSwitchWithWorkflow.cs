using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270101204527_RemoveWorkflowSwitchWithWorkflow : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DELETE FROM automation.workflow_enabled_states AS s
            WHERE NOT EXISTS (SELECT 1 FROM automation.workflows AS w WHERE w.id = s.workflow_id);
            """);

        migrationBuilder.AddForeignKey(
            name: "FK_workflow_enabled_states_workflows_workflow_id",
            schema: "automation",
            table: "workflow_enabled_states",
            column: "workflow_id",
            principalSchema: "automation",
            principalTable: "workflows",
            principalColumn: "id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_workflow_enabled_states_workflows_workflow_id",
            schema: "automation",
            table: "workflow_enabled_states");
    }
}
