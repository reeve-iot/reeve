using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261222092916_AddUserNotifications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "is_notification_sink",
            schema: "integration",
            table: "plugin_instances",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AlterColumn<int>(
            name: "severity",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "integer",
            nullable: true,
            oldClrType: typeof(int),
            oldType: "integer");

        migrationBuilder.AlterColumn<int>(
            name: "occurrence",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "integer",
            nullable: true,
            oldClrType: typeof(int),
            oldType: "integer");

        migrationBuilder.AlterColumn<string>(
            name: "fingerprint",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64);

        migrationBuilder.AlterColumn<Guid>(
            name: "alert_id",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "uuid",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uuid");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "expires_at_utc",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "timestamp with time zone",
            nullable: false,
            defaultValueSql: "now() + interval '24 hours'");

        migrationBuilder.AddColumn<long>(
            name: "user_notification_id",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "user_notifications",
            schema: "core",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                level = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                camera_media = table.Column<string>(type: "jsonb", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_notifications", x => x.id);
                table.ForeignKey(
                    name: "FK_user_notifications_users_user_id",
                    column: x => x.user_id,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_alert_delivery_outbox_user_notification_sink",
            schema: "core",
            table: "alert_delivery_outbox",
            columns: new[] { "user_notification_id", "sink_instance_id" },
            unique: true,
            filter: "user_notification_id IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "ck_alert_delivery_outbox_parent",
            schema: "core",
            table: "alert_delivery_outbox",
            sql: "num_nonnulls(alert_id, user_notification_id) = 1");

        migrationBuilder.CreateIndex(
            name: "ix_user_notifications_user",
            schema: "core",
            table: "user_notifications",
            columns: new[] { "user_id", "id" });

        migrationBuilder.AddForeignKey(
            name: "FK_alert_delivery_outbox_user_notifications_user_notification_~",
            schema: "core",
            table: "alert_delivery_outbox",
            column: "user_notification_id",
            principalSchema: "core",
            principalTable: "user_notifications",
            principalColumn: "id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_alert_delivery_outbox_user_notifications_user_notification_~",
            schema: "core",
            table: "alert_delivery_outbox");

        migrationBuilder.DropTable(
            name: "user_notifications",
            schema: "core");

        migrationBuilder.DropIndex(
            name: "ux_alert_delivery_outbox_user_notification_sink",
            schema: "core",
            table: "alert_delivery_outbox");

        migrationBuilder.DropCheckConstraint(
            name: "ck_alert_delivery_outbox_parent",
            schema: "core",
            table: "alert_delivery_outbox");

        migrationBuilder.DropColumn(
            name: "is_notification_sink",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.DropColumn(
            name: "expires_at_utc",
            schema: "core",
            table: "alert_delivery_outbox");

        migrationBuilder.DropColumn(
            name: "user_notification_id",
            schema: "core",
            table: "alert_delivery_outbox");

        migrationBuilder.AlterColumn<int>(
            name: "severity",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "integer",
            nullable: false,
            defaultValue: 0,
            oldClrType: typeof(int),
            oldType: "integer",
            oldNullable: true);

        migrationBuilder.AlterColumn<int>(
            name: "occurrence",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "integer",
            nullable: false,
            defaultValue: 0,
            oldClrType: typeof(int),
            oldType: "integer",
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "fingerprint",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            defaultValue: "",
            oldClrType: typeof(string),
            oldType: "character varying(64)",
            oldMaxLength: 64,
            oldNullable: true);

        migrationBuilder.AlterColumn<Guid>(
            name: "alert_id",
            schema: "core",
            table: "alert_delivery_outbox",
            type: "uuid",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
            oldClrType: typeof(Guid),
            oldType: "uuid",
            oldNullable: true);
    }
}
