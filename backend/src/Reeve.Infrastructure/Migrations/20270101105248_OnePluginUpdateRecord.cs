using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270101105248_OnePluginUpdateRecord : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            WITH removed AS (
                DELETE FROM integration.plugin_installations AS older
                USING integration.plugin_installations AS newer
                WHERE newer."PluginTypeId" = older."PluginTypeId"
                  AND (newer."UpdatedAtUtc" > older."UpdatedAtUtc"
                       OR (newer."UpdatedAtUtc" = older."UpdatedAtUtc" AND newer."RepositoryId" < older."RepositoryId"))
                RETURNING older."RepositoryId", older."PluginTypeId")
            DELETE FROM integration.plugin_grants AS stale
            USING removed
            WHERE stale."RepositoryId" = removed."RepositoryId" AND stale."PluginTypeId" = removed."PluginTypeId"
              AND stale."RepositoryId" <> '00000000-0000-0000-0000-0000000000b1';
            """);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "abandon_requested_utc",
            schema: "integration",
            table: "plugin_operations",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "candidate_json",
            schema: "integration",
            table: "plugin_operations",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "committed_utc",
            schema: "integration",
            table: "plugin_operations",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "is_subscription_attempt",
            schema: "integration",
            table: "plugin_operations",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "outcome",
            schema: "integration",
            table: "plugin_operations",
            type: "character varying(30)",
            maxLength: 30,
            nullable: true);

        migrationBuilder.AddColumn<Guid[]>(
            name: "workload_update_intent_ids",
            schema: "integration",
            table: "plugin_operations",
            type: "uuid[]",
            nullable: false,
            defaultValue: new Guid[0]);

        migrationBuilder.Sql(
            """
            UPDATE integration.plugin_operations AS o
            SET committed_utc = GREATEST(i."UpdatedAtUtc", o.started_utc)
            FROM integration.plugin_installations AS i
            WHERE o.finished_utc IS NULL AND o.kind <> 'Uninstall'
              AND i."PluginTypeId" = o.plugin_type_id AND i."RepositoryId" = o.repository_id AND i."InstalledVersion" = o.to_version
              AND (o.from_version IS DISTINCT FROM o.to_version OR i."UpdatedAtUtc" >= o.started_utc);
            """);

        migrationBuilder.Sql(
            """
            DO $conversion$
            BEGIN
                IF to_regclass('workloads.workload_update_intents') IS NULL THEN
                    RETURN;
                END IF;

                WITH owned AS (SELECT o.id AS operation_id, n.id AS intent_id, n.created_at_utc, n.error,
                        n.id IS NOT DISTINCT FROM o.workload_update_intent_id AS recorded
                    FROM integration.plugin_operations AS o
                    JOIN workloads.workload_update_intents AS n
                      ON n.id = o.workload_update_intent_id
                      OR n.cohort_id = (SELECT c.cohort_id FROM workloads.workload_update_intents AS c WHERE c.id = o.workload_update_intent_id)
                      OR (n.to_version = o.to_version AND n.created_at_utc >= o.started_utc
                          AND EXISTS (SELECT 1 FROM workloads.workload_instances AS w
                              WHERE w.module_instance_id = n.module_instance_id AND w.module_id = o.plugin_type_id))
                    WHERE o.finished_utc IS NULL AND o.kind <> 'Uninstall'),
                gathered AS (SELECT operation_id,
                        array_agg(intent_id ORDER BY recorded DESC, created_at_utc, intent_id) AS intent_ids,
                        bool_or(COALESCE(error LIKE 'Update abandoned by operator%', false)) AS abandoned
                    FROM owned
                    GROUP BY operation_id)
                UPDATE integration.plugin_operations AS o
                SET workload_update_intent_ids = g.intent_ids,
                    abandon_requested_utc = CASE WHEN g.abandoned THEN now() END,
                    phase = 'UpdatingContainers'
                FROM gathered AS g
                WHERE o.id = g.operation_id;

                UPDATE integration.plugin_operations AS o
                SET committed_utc = GREATEST(i."UpdatedAtUtc", o.started_utc)
                FROM workloads.workload_modules AS m
                JOIN integration.plugin_installations AS i ON i."PluginTypeId" = m.module_id AND i."RepositoryId"::text = lower(m.source_key)
                WHERE o.finished_utc IS NULL AND o.committed_utc IS NULL AND cardinality(o.workload_update_intent_ids) > 0
                  AND m.module_id = o.plugin_type_id AND i."InstalledVersion" = o.to_version
                  AND o.from_version IS DISTINCT FROM o.to_version;

                UPDATE integration.plugin_operations AS o
                SET candidate_json = jsonb_build_object(
                    'Version', o.to_version,
                    'SignatureStatus', CASE WHEN i."StagedSignatureVersion" = o.to_version THEN i."StagedSignatureStatus" ELSE 0 END,
                    'VerifyingPublicKey', CASE WHEN i."StagedSignatureVersion" = o.to_version THEN i."StagedVerifyingPublicKeyMlDsa65" END,
                    'ArtifactSha256', r."Sha256",
                    'ArtifactManifestJson', r."ManifestJson"::text,
                    'GrantedCodes', to_jsonb(string_to_array(g.granted_codes_csv, ',')),
                    'GrantedDeviceTypes', to_jsonb(string_to_array(g.granted_device_types_csv, ',')),
                    'GrantedHosts', to_jsonb(string_to_array(g.granted_hosts_csv, ',')),
                    'ConsentJson', g.consented_profile_json::text)
                FROM integration.plugin_grants AS g
                JOIN integration.plugin_repository_releases AS r ON r."RepositoryId" = g."RepositoryId"
                LEFT JOIN integration.plugin_installations AS i
                    ON i."RepositoryId" = g."RepositoryId" AND i."PluginTypeId" = g."PluginTypeId"
                WHERE o.finished_utc IS NULL AND o.committed_utc IS NULL AND cardinality(o.workload_update_intent_ids) > 0
                  AND g."RepositoryId" = o.repository_id AND g."PluginTypeId" = o.plugin_type_id AND r."Version" = o.to_version
                  AND NOT EXISTS (SELECT 1 FROM workloads.workload_modules AS m
                      WHERE m.module_id = o.plugin_type_id AND lower(m.source_key) <> o.repository_id::text);
            END
            $conversion$;
            """);

        migrationBuilder.Sql(
            """
            UPDATE integration.plugin_grants AS g
            SET consented_profile_json = NULLIF(g.update_restore_point_json::jsonb ->> 'PriorConsent', '')::jsonb,
                "UpdatedAtUtc" = now()
            WHERE g.update_restore_point_json IS NOT NULL
              AND (g.update_restore_point_json::jsonb ->> 'FromVersion') IS NOT DISTINCT FROM g.installed_version
              AND (g.update_restore_point_json::jsonb ->> 'ToVersion') IS DISTINCT FROM g.installed_version
              AND NOT EXISTS (SELECT 1 FROM integration.plugin_installations AS i
                  WHERE i."RepositoryId" = g."RepositoryId" AND i."PluginTypeId" = g."PluginTypeId"
                    AND i."InstalledVersion" = g.update_restore_point_json::jsonb ->> 'ToVersion')
              AND (g.update_restore_point_json::jsonb ->> 'PriorConsent') IS NOT NULL
              AND g.consented_profile_json::jsonb IS NOT DISTINCT FROM NULLIF(g.update_restore_point_json::jsonb ->> 'StagedConsent', '')::jsonb
              AND (g.update_restore_point_json::jsonb ->> 'StagedConsent') IS NOT NULL;
            """);

        migrationBuilder.Sql(
            """
            UPDATE integration.plugin_grants AS g
            SET granted_codes_csv = array_to_string(ARRAY(SELECT jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'PriorCodes')), ','),
                granted_device_types_csv = array_to_string(ARRAY(SELECT jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'PriorDeviceTypes')), ','),
                granted_hosts_csv = array_to_string(ARRAY(SELECT jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'PriorHosts')), ','),
                "UpdatedAtUtc" = now()
            WHERE g.update_restore_point_json IS NOT NULL
              AND (g.update_restore_point_json::jsonb ->> 'FromVersion') IS NOT DISTINCT FROM g.installed_version
              AND (g.update_restore_point_json::jsonb ->> 'ToVersion') IS DISTINCT FROM g.installed_version
              AND NOT EXISTS (SELECT 1 FROM integration.plugin_installations AS i
                  WHERE i."RepositoryId" = g."RepositoryId" AND i."PluginTypeId" = g."PluginTypeId"
                    AND i."InstalledVersion" = g.update_restore_point_json::jsonb ->> 'ToVersion')
              AND string_to_array(g.granted_codes_csv, ',') @> ARRAY(SELECT jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedCodes'))
              AND string_to_array(g.granted_codes_csv, ',') <@ ARRAY(SELECT jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedCodes'))
              AND string_to_array(lower(g.granted_device_types_csv), ',') @> ARRAY(SELECT lower(jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedDeviceTypes')))
              AND string_to_array(lower(g.granted_device_types_csv), ',') <@ ARRAY(SELECT lower(jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedDeviceTypes')))
              AND string_to_array(lower(g.granted_hosts_csv), ',') @> ARRAY(SELECT lower(jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedHosts')))
              AND string_to_array(lower(g.granted_hosts_csv), ',') <@ ARRAY(SELECT lower(jsonb_array_elements_text(g.update_restore_point_json::jsonb -> 'StagedHosts')));
            """);

        migrationBuilder.Sql(
            """
            DELETE FROM integration.plugin_grants AS g
            USING integration.plugin_operations AS o
            WHERE o.finished_utc IS NULL AND o.kind <> 'Uninstall' AND o.committed_utc IS NULL
              AND g."RepositoryId" = o.repository_id AND g."PluginTypeId" = o.plugin_type_id
              AND g.installed_version IS NULL AND g."RepositoryId" <> '00000000-0000-0000-0000-0000000000b1';
            """);

        migrationBuilder.Sql(
            """
            WITH counted AS (
                UPDATE integration.plugin_operations AS o
                SET is_subscription_attempt = true
                FROM integration.plugin_auto_update_subscriptions AS s
                WHERE o.finished_utc IS NULL AND o.kind <> 'Uninstall'
                  AND o.plugin_type_id = s."PluginTypeId" AND o.to_version = s."AutoUpdateAttemptVersion"
                  AND s."AutoUpdateAttemptStartedUtc" IS NOT NULL
                RETURNING s."Id" AS subscription_id)
            UPDATE integration.plugin_auto_update_subscriptions AS s
            SET "AutoUpdateAttempts" = GREATEST(s."AutoUpdateAttempts" - 1, 0)
            FROM counted
            WHERE s."Id" = counted.subscription_id;
            """);

        migrationBuilder.DropIndex(
            name: "IX_plugin_installations_RepositoryId_PluginTypeId",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "workload_update_intent_id",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "StagedSignatureStatus",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "StagedSignatureVersion",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "StagedVerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "update_restore_point_json",
            schema: "integration",
            table: "plugin_grants");

        migrationBuilder.DropColumn(
            name: "AutoUpdateAttemptStartedUtc",
            schema: "integration",
            table: "plugin_auto_update_subscriptions");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_installations_PluginTypeId",
            schema: "integration",
            table: "plugin_installations",
            column: "PluginTypeId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_plugin_installations_PluginTypeId",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "abandon_requested_utc",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "candidate_json",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "committed_utc",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "is_subscription_attempt",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "outcome",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.DropColumn(
            name: "workload_update_intent_ids",
            schema: "integration",
            table: "plugin_operations");

        migrationBuilder.AddColumn<Guid>(
            name: "workload_update_intent_id",
            schema: "integration",
            table: "plugin_operations",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "StagedSignatureStatus",
            schema: "integration",
            table: "plugin_installations",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "StagedSignatureVersion",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StagedVerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "update_restore_point_json",
            schema: "integration",
            table: "plugin_grants",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AutoUpdateAttemptStartedUtc",
            schema: "integration",
            table: "plugin_auto_update_subscriptions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.Sql(
            "CREATE UNIQUE INDEX \"IX_plugin_installations_RepositoryId_PluginTypeId\" "
            + "ON integration.plugin_installations (\"RepositoryId\", lower(\"PluginTypeId\"));");
    }
}
