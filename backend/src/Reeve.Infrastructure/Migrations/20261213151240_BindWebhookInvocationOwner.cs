using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261213151240_BindWebhookInvocationOwner : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "OwnerUserId",
            schema: "automations",
            table: "webhook_invocations",
            type: "uuid",
            nullable: true);

        migrationBuilder.Sql("""DELETE FROM automations.webhook_invocations WHERE "OwnerUserId" IS NULL;""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "OwnerUserId",
            schema: "automations",
            table: "webhook_invocations");
    }
}
