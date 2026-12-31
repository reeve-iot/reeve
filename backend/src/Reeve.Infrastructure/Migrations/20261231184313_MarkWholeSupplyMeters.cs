using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261231184313_MarkWholeSupplyMeters : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "MeasuresWholeSupply",
            schema: "utility",
            table: "utility_meters",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql(
            """
            UPDATE utility.utility_meters AS main SET "MeasuresWholeSupply" = TRUE
            WHERE main."UtilityType" = 0 AND main."ParentMeterId" IS NULL AND main."IncludeInCalculations"
              AND EXISTS (SELECT 1 FROM utility.utility_meters AS child
                          WHERE child."ParentMeterId" = main."Id" AND child."UtilityType" = 0);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "MeasuresWholeSupply",
            schema: "utility",
            table: "utility_meters");
    }
}
