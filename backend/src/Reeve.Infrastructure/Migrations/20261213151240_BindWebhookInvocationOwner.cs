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
        // Old rows may have been stored under another owner's ID. Leave them unassigned.
        migrationBuilder.AddColumn<Guid>(
            name: "OwnerUserId",
            schema: "automations",
            table: "webhook_invocations",
            type: "uuid",
            nullable: true);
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
