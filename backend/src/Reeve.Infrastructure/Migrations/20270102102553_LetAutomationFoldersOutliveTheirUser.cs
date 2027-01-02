using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270102102553_LetAutomationFoldersOutliveTheirUser : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_automation_folders_users_CreatedByUserId",
            schema: "automation",
            table: "automation_folders");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddForeignKey(
            name: "FK_automation_folders_users_CreatedByUserId",
            schema: "automation",
            table: "automation_folders",
            column: "CreatedByUserId",
            principalSchema: "auth",
            principalTable: "users",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }
}
