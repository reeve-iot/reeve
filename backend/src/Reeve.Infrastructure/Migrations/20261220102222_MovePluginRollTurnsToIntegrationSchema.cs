using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220102222_MovePluginRollTurnsToIntegrationSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // CONTRACT (expand 1.6.0): full stop, builds one release back read the table in the schema this leaves
        migrationBuilder.RenameTable(
            name: "plugin_roll_turns",
            schema: "cluster",
            newName: "plugin_roll_turns",
            newSchema: "integration");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "cluster");

        migrationBuilder.RenameTable(
            name: "plugin_roll_turns",
            schema: "integration",
            newName: "plugin_roll_turns",
            newSchema: "cluster");
    }
}
