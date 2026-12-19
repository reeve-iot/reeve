using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261219033916_RetirePooledTriggerUnarmedAlerts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE core.alerts SET state = 'Resolved', active = false, resolved_at_utc = now() "
            + "WHERE kind = 'automation.pooled_trigger_unarmed' AND state = 'Open';");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {

    }
}
