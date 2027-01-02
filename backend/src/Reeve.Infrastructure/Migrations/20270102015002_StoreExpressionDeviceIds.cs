using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270102015002_StoreExpressionDeviceIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            WITH RECURSIVE
            live AS (SELECT "Id" AS device_id, "FriendlyName" AS name, replace("Id"::text, '-', '') AS hex
                FROM core.logical_devices
                WHERE retired_at_utc IS NULL),
            device AS (SELECT name, min(hex) AS hex, min(device_id::text)::uuid AS device_id
                FROM live
                GROUP BY name
                HAVING count(*) = 1),
            nameable AS (SELECT name, hex, device_id
                FROM device
                WHERE NOT EXISTS (SELECT 1 FROM live WHERE live.hex = lower(device.name))),
            stored AS (SELECT "Id" AS id, "HelperId" AS helper_id, "DependencyKey" AS old_key,
                    split_part("DependencyKey", ':', 1) AS prefix,
                    split_part("DependencyKey", ':', 2) AS segment,
                    split_part("DependencyKey", ':', 3) AS member
                FROM automation.helper_expression_dependencies),
            by_device AS (SELECT s.id, s.helper_id, s.prefix, s.segment, n.hex,
                    s.prefix || ':' || n.hex || substr(s.old_key, length(s.prefix) + length(s.segment) + 2) AS new_key
                FROM stored s
                JOIN nameable n ON n.name = s.segment
                WHERE s.prefix IN ('device', 'deviceRaw')
                    AND length(s.old_key) - length(s.segment) + length(n.hex) <= 256),
            by_helper AS (SELECT s.id, s.helper_id, s.segment, s.member, replace(h."Id"::text, '-', '') AS hex
                FROM stored s
                JOIN nameable n ON n.name = s.segment
                JOIN automation.helpers h ON h."AttachedToLogicalDeviceId" = n.device_id AND h."Name" = s.member
                WHERE s.prefix = 'helper' AND s.old_key = 'helper:' || s.segment || ':' || s.member),
            change AS (SELECT id, helper_id, new_key FROM by_device
                UNION ALL SELECT id, helper_id, 'helper:' || hex FROM by_helper),
            swap AS (SELECT helper_id,
                    '${' || prefix || '.' || segment || follower AS old_text,
                    '${' || prefix || '.' || hex || follower AS new_text
                FROM by_device
                CROSS JOIN (VALUES ('.'), ('['), ('}')) AS followers (follower)
                UNION SELECT helper_id, '${helper.' || segment || '.' || member || '}', '${helper.' || hex || '}'
                FROM by_helper),
            ordered AS (SELECT helper_id, old_text, new_text,
                    row_number() OVER (PARTITION BY helper_id ORDER BY old_text) AS step
                FROM swap),
            rewritten AS (SELECT "Id" AS helper_id, "ExpressionBody" AS body, 0::bigint AS step
                FROM automation.helpers
                WHERE "ExpressionBody" IS NOT NULL AND "Id" IN (SELECT helper_id FROM ordered)
                UNION ALL SELECT r.helper_id, replace(r.body, o.old_text, o.new_text), o.step
                FROM rewritten r
                JOIN ordered o ON o.helper_id = r.helper_id AND o.step = r.step + 1),
            bodies AS (
                UPDATE automation.helpers h
                SET "ExpressionBody" = converted.body
                FROM (SELECT DISTINCT ON (helper_id) helper_id, body
                    FROM rewritten
                    ORDER BY helper_id, step DESC) AS converted
                WHERE h."Id" = converted.helper_id),
            surplus AS (SELECT c.id
                FROM change c
                WHERE EXISTS (SELECT 1 FROM automation.helper_expression_dependencies k
                        WHERE k."HelperId" = c.helper_id AND k."DependencyKey" = c.new_key)
                    OR EXISTS (SELECT 1 FROM change o
                        WHERE o.helper_id = c.helper_id AND o.new_key = c.new_key AND o.id < c.id)),
            dropped AS (
                DELETE FROM automation.helper_expression_dependencies d
                USING surplus
                WHERE d."Id" = surplus.id)
            UPDATE automation.helper_expression_dependencies d
            SET "DependencyKey" = c.new_key
            FROM change c
            WHERE d."Id" = c.id AND c.id NOT IN (SELECT id FROM surplus);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
