using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222153920_DropWorkloadCommands : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "workload_commands",
            schema: "integration");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "workload_commands",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CorrelationId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DeliverByUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                ErrorCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                PayloadJson = table.Column<string>(type: "jsonb", nullable: true),
                RespondedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ResponseJson = table.Column<string>(type: "jsonb", nullable: true),
                SentToSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_commands", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_workload_commands_instance_id_correlation_id",
            schema: "integration",
            table: "workload_commands",
            columns: new[] { "InstanceId", "CorrelationId" });

        migrationBuilder.CreateIndex(
            name: "ix_workload_commands_instance_id_state",
            schema: "integration",
            table: "workload_commands",
            columns: new[] { "InstanceId", "State" });
    }
}
