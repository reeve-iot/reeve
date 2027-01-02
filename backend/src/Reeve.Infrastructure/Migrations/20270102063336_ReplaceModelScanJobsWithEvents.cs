using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270102063336_ReplaceModelScanJobsWithEvents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            INSERT INTO core.business_events (id, type, payload, raised_at_utc, attempts, failing_domains)
            (SELECT gen_random_uuid(), 'devices.model-changed',
                jsonb_build_object('deviceId', device_id, 'cause', CASE
                    WHEN kind = 'settle' THEN jsonb_build_object('kind', 'settle')
                    WHEN model_event_id IS NULL THEN jsonb_build_object('kind', 'passthrough', 'changedKeys', to_jsonb(NULLIF(changed_keys, '{}')))
                    ELSE jsonb_build_object('kind', 'structural', 'modelEventId', model_event_id)
                END),
                created_at, 0, '{}'
            FROM core.device_model_jobs
            WHERE kind IN ('revalidate', 'settle') AND state IN ('queued', 'running'));

            DELETE FROM core.device_model_jobs WHERE kind IN ('revalidate', 'settle');

            INSERT INTO core.business_events (id, type, payload, raised_at_utc, attempts, failing_domains)
            (SELECT gen_random_uuid(), 'references.missing-changed',
                jsonb_build_object('kind', 'Helper', 'ids', jsonb_agg(DISTINCT "HelperId")), now(), 0, '{}'
            FROM automation.helper_expression_dependencies
            HAVING count(*) > 0);

            INSERT INTO core.business_events (id, type, payload, raised_at_utc, attempts, failing_domains)
            (SELECT gen_random_uuid(), 'references.missing-changed',
                jsonb_build_object('kind', 'Automation', 'ids', jsonb_agg("Id")), now(), 0, '{}'
            FROM automation.automations
            HAVING count(*) > 0);

            INSERT INTO core.business_events (id, type, payload, raised_at_utc, attempts, failing_domains)
            (SELECT gen_random_uuid(), 'automations.hold-causes-changed',
                jsonb_build_object('automationIds', jsonb_agg(DISTINCT automation_id)), now(), 0, '{}'
            FROM automation.automation_holds
            HAVING count(*) > 0);

            INSERT INTO core.business_events (id, type, payload, raised_at_utc, attempts, failing_domains)
            (SELECT gen_random_uuid(), 'automations.holds-changed',
                jsonb_build_object('automationIds', jsonb_agg(automation_id), 'resumed', '[]'::jsonb, 'atUtc', now()), now(), 0, '{}'
            FROM (SELECT automation_id FROM automation.automation_holds
                UNION SELECT subject_automation_id::uuid FROM core.alerts
                WHERE kind = 'automation.disabled' AND active AND subject_automation_id IS NOT NULL) AS judged
            HAVING count(*) > 0);
            """);

        migrationBuilder.DropIndex(
            name: "ux_device_model_jobs_passthrough_open_device",
            schema: "core",
            table: "device_model_jobs");

        migrationBuilder.DropIndex(
            name: "ux_device_model_jobs_revalidate_event",
            schema: "core",
            table: "device_model_jobs");

        migrationBuilder.DropIndex(
            name: "ux_device_model_jobs_settle_open_device",
            schema: "core",
            table: "device_model_jobs");

        migrationBuilder.DropColumn(
            name: "changed_keys",
            schema: "core",
            table: "device_model_jobs");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string[]>(
            name: "changed_keys",
            schema: "core",
            table: "device_model_jobs",
            type: "text[]",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_device_model_jobs_passthrough_open_device",
            schema: "core",
            table: "device_model_jobs",
            column: "device_id",
            unique: true,
            filter: "kind = 'revalidate' AND model_event_id IS NULL AND state = 'queued'");

        migrationBuilder.CreateIndex(
            name: "ux_device_model_jobs_revalidate_event",
            schema: "core",
            table: "device_model_jobs",
            column: "model_event_id",
            unique: true,
            filter: "kind = 'revalidate' AND model_event_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_device_model_jobs_settle_open_device",
            schema: "core",
            table: "device_model_jobs",
            column: "device_id",
            unique: true,
            filter: "kind = 'settle' AND state = 'queued'");
    }
}
