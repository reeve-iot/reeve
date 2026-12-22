using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222155049_AddSessionsAndOneTimeTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "one_time_tokens",
            schema: "auth",
            columns: table => new
            {
                KeyHash = table.Column<string>(type: "text", nullable: false),
                Purpose = table.Column<string>(type: "text", nullable: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_one_time_tokens", x => new { x.KeyHash, x.Purpose });
            })
            .Annotation("Npgsql:UnloggedTable", true);

        migrationBuilder.CreateTable(
            name: "user_sessions",
            schema: "auth",
            columns: table => new
            {
                Key = table.Column<string>(type: "text", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                UserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                OidcProviderId = table.Column<Guid>(type: "uuid", nullable: true),
                IdpRefreshTokenProtected = table.Column<string>(type: "text", nullable: true),
                IdpAccessTokenExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastOidcRoleSyncAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_sessions", x => x.Key);
                table.ForeignKey(
                    name: "FK_user_sessions_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_one_time_tokens_ExpiresAt",
            schema: "auth",
            table: "one_time_tokens",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_user_sessions_ExpiresAt",
            schema: "auth",
            table: "user_sessions",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_user_sessions_UserId",
            schema: "auth",
            table: "user_sessions",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "one_time_tokens",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_sessions",
            schema: "auth");
    }
}
