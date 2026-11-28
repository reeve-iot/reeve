using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using NpgsqlTypes;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Reeve.Infrastructure.Migrations;

public partial class InitialSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "core");

        migrationBuilder.EnsureSchema(
            name: "integration");

        migrationBuilder.EnsureSchema(
            name: "automation");

        migrationBuilder.EnsureSchema(
            name: "blueprints");

        migrationBuilder.EnsureSchema(
            name: "bootstrap");

        migrationBuilder.EnsureSchema(
            name: "auth");

        migrationBuilder.EnsureSchema(
            name: "telemetry");

        migrationBuilder.EnsureSchema(
            name: "discovery");

        migrationBuilder.EnsureSchema(
            name: "cluster");

        migrationBuilder.EnsureSchema(
            name: "utility");

        migrationBuilder.EnsureSchema(
            name: "dashboard");

        migrationBuilder.EnsureSchema(
            name: "automations");

        migrationBuilder.EnsureSchema(
            name: "widgets");

        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:pgcrypto", ",,")
            .Annotation("Npgsql:PostgresExtension:timescaledb", ",,");

        migrationBuilder.CreateTable(
            name: "applied_snapshot_heads",
            schema: "core",
            columns: table => new
            {
                feature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                active_version = table.Column<int>(type: "integer", nullable: true),
                last_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                pending_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                pending_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                pending_reason = table.Column<string>(type: "text", nullable: true),
                pending_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                effects_done_version = table.Column<int>(type: "integer", nullable: true),
                effects_error = table.Column<string>(type: "text", nullable: true),
                effects_failing_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                released_by = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                released_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_applied_snapshot_heads", x => x.feature);
            });

        migrationBuilder.CreateTable(
            name: "applied_snapshot_versions",
            schema: "core",
            columns: table => new
            {
                feature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                superseded_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_applied_snapshot_versions", x => new { x.feature, x.version });
            });

        migrationBuilder.CreateTable(
            name: "audit_entries",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: true),
                EventType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Scope = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                MetadataJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_entries", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "blocked_egress_event",
            schema: "integration",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                host = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                port = table.Column<int>(type: "integer", nullable: true),
                scheme = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                resolved_ip = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                subsystem = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                plugin_type_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                workflow_execution_id = table.Column<Guid>(type: "uuid", nullable: true),
                actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                first_seen_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_seen_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                occurrence_count = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blocked_egress_event", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "blueprint_installations",
            schema: "blueprints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                BlueprintId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                InstalledVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                SourceVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false, defaultValue: ""),
                PinnedToVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                InstalledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                InstalledByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                InputBindingsJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                Status = table.Column<string>(type: "text", nullable: false, defaultValue: "Active"),
                WorkflowSwitchedOffByBindingError = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blueprint_installations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "blueprint_repositories",
            schema: "blueprints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, defaultValue: "main"),
                Path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false, defaultValue: "/"),
                RawUrlTemplate = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Strategy = table.Column<int>(type: "integer", nullable: false, defaultValue: 2),
                Ref = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                CredentialId = table.Column<Guid>(type: "uuid", nullable: true),
                LastFetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastCommitSha = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                LastSyncStatus = table.Column<int>(type: "integer", nullable: false),
                LastSyncError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                TrustLevel = table.Column<int>(type: "integer", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                OwnerIndexId = table.Column<Guid>(type: "uuid", nullable: true),
                OwnerIndexAdopted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blueprint_repositories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "boot_state",
            schema: "bootstrap",
            columns: table => new
            {
                Singleton = table.Column<bool>(type: "boolean", nullable: false),
                ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                LastSuccessfulBootUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastFailureUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastFailureReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_boot_state", x => x.Singleton);
                table.CheckConstraint("CK_boot_state_singleton", "\"Singleton\" = true");
            });

        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                FriendlyName = table.Column<string>(type: "text", nullable: true),
                Xml = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_data_protection_keys", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "device_event_logs",
            schema: "telemetry",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ButtonIndex = table.Column<int>(type: "integer", nullable: true),
                ClickCount = table.Column<int>(type: "integer", nullable: true),
                SceneId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                RawJson = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                ObjectClass = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Zone = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Confidence = table.Column<double>(type: "double precision", nullable: true),
                ChimeSound = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                EventId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Plate = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                PlateScore = table.Column<double>(type: "double precision", nullable: true),
                SoundClass = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_event_logs", x => new { x.OccurredAtUtc, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "device_model_events",
            schema: "core",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<Guid>(type: "uuid", nullable: false),
                source_id = table.Column<Guid>(type: "uuid", nullable: false),
                origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                classification = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                old_descriptor = table.Column<string>(type: "jsonb", nullable: true),
                new_descriptor = table.Column<string>(type: "jsonb", nullable: true),
                deltas = table.Column<string>(type: "jsonb", nullable: false),
                rewrites = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                exposure = table.Column<string>(type: "jsonb", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_model_events", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "device_model_jobs",
            schema: "core",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                source_id = table.Column<Guid>(type: "uuid", nullable: true),
                device_id = table.Column<Guid>(type: "uuid", nullable: false),
                options = table.Column<string>(type: "jsonb", nullable: false),
                requester_id = table.Column<Guid>(type: "uuid", nullable: true),
                state = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                result_reason = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: true),
                attempts = table.Column<int>(type: "integer", nullable: false),
                claimed_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                model_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                changed_keys = table.Column<string[]>(type: "text[]", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_model_jobs", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "device_state_events",
            schema: "telemetry",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                StateProperty = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PreviousValue = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                NewValue = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                EventSource = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_state_events", x => new { x.OccurredAtUtc, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "device_telemetry",
            schema: "telemetry",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RecordedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                MetricName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NumericValue = table.Column<double>(type: "double precision", nullable: true),
                TextValue = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                BoolValue = table.Column<bool>(type: "boolean", nullable: true),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Quality = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_telemetry", x => new { x.RecordedAtUtc, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "discovered_candidates",
            schema: "discovery",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Identifier = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                SuggestedPluginTypeId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DismissedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_discovered_candidates", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "egress_allowlist_entry",
            schema: "integration",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<int>(type: "integer", nullable: false),
                pattern = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_egress_allowlist_entry", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "homes",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Latitude = table.Column<double>(type: "double precision", nullable: true),
                Longitude = table.Column<double>(type: "double precision", nullable: true),
                RadiusMeters = table.Column<double>(type: "double precision", nullable: false),
                time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: "Etc/UTC"),
                locale = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                currency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_homes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "integration_events",
            schema: "telemetry",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                IntegrationKind = table.Column<int>(type: "integer", nullable: true),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                Severity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                EventCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PayloadSummary = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_events", x => new { x.OccurredAtUtc, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "integration_settings",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                IntegrationKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                SettingKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ValueJson = table.Column<string>(type: "jsonb", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_settings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "media_plane_viewer_negotiations",
            schema: "telemetry",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                answered = table.Column<bool>(type: "boolean", nullable: false),
                plane_srflx = table.Column<bool>(type: "boolean", nullable: false),
                plane_public_host = table.Column<bool>(type: "boolean", nullable: false),
                viewer_srflx = table.Column<bool>(type: "boolean", nullable: false),
                viewer_network = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                result = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                pair = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                ice_connected = table.Column<bool>(type: "boolean", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_media_plane_viewer_negotiations", x => new { x.started_at, x.id });
                table.CheckConstraint("ck_media_plane_viewer_negotiations_pair", "pair IS NULL OR pair IN ('lan', 'public-port', 'stun', 'relay')");
                table.CheckConstraint("ck_media_plane_viewer_negotiations_result", "result IN ('connected', 'fell-back', 'no-fallback', 'unreported')");
                table.CheckConstraint("ck_media_plane_viewer_negotiations_viewer_network", "viewer_network IN ('home', 'outside', 'unknown')");
            });

        migrationBuilder.CreateTable(
            name: "merge_suggestions",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LeftLogicalDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                RightLogicalDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                MatchKind = table.Column<int>(type: "integer", nullable: false),
                MatchValue = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Dismissed = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DismissedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_merge_suggestions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "node_hardware_inventory",
            schema: "discovery",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                NodeName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                DeviceKind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                DevicePath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                Label = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                AttributesJson = table.Column<string>(type: "jsonb", nullable: true),
                FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_node_hardware_inventory", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "object_storage",
            schema: "core",
            columns: table => new
            {
                @namespace = table.Column<string>(name: "namespace", type: "text", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                data = table.Column<byte[]>(type: "bytea", nullable: false),
                size_bytes = table.Column<long>(type: "bigint", nullable: false),
                sensitive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_object_storage", x => new { x.@namespace, x.key });
            });

        migrationBuilder.CreateTable(
            name: "object_storage_migration",
            schema: "core",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                sequence = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                source_backend = table.Column<string>(type: "text", nullable: false),
                target_backend = table.Column<string>(type: "text", nullable: false),
                target_config = table.Column<string>(type: "jsonb", nullable: false),
                status = table.Column<string>(type: "text", nullable: false),
                total_objects = table.Column<long>(type: "bigint", nullable: true),
                copied_objects = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                error = table.Column<string>(type: "text", nullable: true),
                started_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_object_storage_migration", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "object_storage_providers",
            schema: "core",
            columns: table => new
            {
                name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                settings = table.Column<string>(type: "jsonb", nullable: false),
                secret_ciphertext = table.Column<byte[]>(type: "bytea", nullable: true),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_object_storage_providers", x => x.name);
            });

        migrationBuilder.CreateTable(
            name: "onboarding_sessions",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                PrincipalId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                PluginInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                NodeId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                FailureKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                FailureReason = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                DeviceRef = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastActivityAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CommissioningStartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                NodeCommissionedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Version = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_onboarding_sessions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "permissions",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                IsSystem = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_permissions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_grants",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                PluginTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                granted_codes_csv = table.Column<string>(type: "text", nullable: false),
                granted_device_types_csv = table.Column<string>(type: "text", nullable: false),
                granted_hosts_csv = table.Column<string>(type: "text", nullable: false),
                installed_version = table.Column<string>(type: "text", nullable: true),
                update_restore_point_json = table.Column<string>(type: "jsonb", nullable: true),
                consented_profile_json = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_grants", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_installations",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                PluginTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                InstalledVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                InstalledByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                InstalledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SignatureStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                VerifyingPublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                StagedSignatureVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                StagedSignatureStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                StagedVerifyingPublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                ArtifactSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ArtifactManifestJson = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_installations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_instances",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PluginTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConfigRevision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                SignatureStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                VerifyingPublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                RequiresReauth = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                sensitive_field_names_json = table.Column<string>(type: "text", nullable: true),
                deletion_holder = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                deleting_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                deletion_cause = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_instances", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_repositories",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Slug = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                Provider = table.Column<int>(type: "integer", nullable: false),
                CredentialId = table.Column<Guid>(type: "uuid", nullable: true),
                OwnerIndexId = table.Column<Guid>(type: "uuid", nullable: true),
                OwnerIndexAdopted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                LastSyncedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSyncError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                SignedByIdentifier = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ProposedPublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                ProposedSignedByIdentifier = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ProposedByIndexId = table.Column<Guid>(type: "uuid", nullable: true),
                ProposedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_repositories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_roll_turns",
            schema: "cluster",
            columns: table => new
            {
                plugin_type_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                turn_id = table.Column<Guid>(type: "uuid", nullable: false),
                replica_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                target_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                claimed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                released_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                outcome_reason = table.Column<string>(type: "text", nullable: true),
                halted_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                halted_reason = table.Column<string>(type: "text", nullable: true),
                halted_replica_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                halt_id = table.Column<Guid>(type: "uuid", nullable: true),
                halted_faults = table.Column<string>(type: "jsonb", nullable: true),
                acknowledged = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                interrupted_turns = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                retried_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                retried_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                given_up_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                given_up_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_roll_turns", x => x.plugin_type_id);
            });

        migrationBuilder.CreateTable(
            name: "plugin_uninstall_tombstones",
            schema: "core",
            columns: table => new
            {
                type_id = table.Column<string>(type: "text", nullable: false),
                uninstalled_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_uninstall_tombstones", x => x.type_id);
            });

        migrationBuilder.CreateTable(
            name: "repository_credentials",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Host = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                EncryptedToken = table.Column<string>(type: "text", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_repository_credentials", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "resource_indexes",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Priority = table.Column<int>(type: "integer", nullable: false),
                CredentialId = table.Column<Guid>(type: "uuid", nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                ETag = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                LastGeneratedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSyncedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSyncError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PublisherPublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: true),
                PublisherSignedByIdentifier = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_resource_indexes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "roles",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NormalizedName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                IsSystem = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_roles", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "runtime_settings",
            schema: "core",
            columns: table => new
            {
                category = table.Column<string>(type: "text", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                value = table.Column<string>(type: "jsonb", nullable: false),
                sensitive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_runtime_settings", x => new { x.category, x.key });
            });

        migrationBuilder.CreateTable(
            name: "shared_dashboards",
            schema: "dashboard",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shared_dashboards", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "tariff_plans",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                UtilityType = table.Column<int>(type: "integer", nullable: false),
                Currency = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                ValidFrom = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ValidTo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                BillingPeriodStartDay = table.Column<int>(type: "integer", nullable: false),
                Mode = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tariff_plans", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "trusted_signing_keys",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PublicKeyEd25519 = table.Column<string>(type: "character varying(44)", maxLength: 44, nullable: false),
                SignedByIdentifier = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                TrustedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TrustedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevokedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_trusted_signing_keys", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "user_dashboards",
            schema: "dashboard",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_dashboards", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "user_geofence_signals",
            schema: "core",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                GeofenceId = table.Column<Guid>(type: "uuid", nullable: false),
                IsInside = table.Column<bool>(type: "boolean", nullable: false),
                LastEmittedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_geofence_signals", x => new { x.UserId, x.GeofenceId });
            });

        migrationBuilder.CreateTable(
            name: "users",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NormalizedUserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false),
                IsBuiltInAdministrator = table.Column<bool>(type: "boolean", nullable: false),
                onboarding_completed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FailedLoginAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                LastFailedLoginAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LockoutUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "webhook_invocations",
            schema: "automations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                WebhookId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                HeadersJson = table.Column<string>(type: "jsonb", nullable: true),
                BodyJson = table.Column<string>(type: "text", nullable: true),
                SourceIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                StatusCode = table.Column<int>(type: "integer", nullable: false),
                ExecutionLogId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_webhook_invocations", x => new { x.Timestamp, x.Id });
            });

        migrationBuilder.CreateTable(
            name: "widget_repositories",
            schema: "widgets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, defaultValue: "main"),
                Path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false, defaultValue: "/"),
                RawUrlTemplate = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Strategy = table.Column<int>(type: "integer", nullable: false, defaultValue: 2),
                Ref = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                CredentialId = table.Column<Guid>(type: "uuid", nullable: true),
                Provider = table.Column<int>(type: "integer", nullable: false),
                LastFetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastCommitSha = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                LastSyncStatus = table.Column<int>(type: "integer", nullable: false),
                LastSyncError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                TrustLevel = table.Column<int>(type: "integer", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                OwnerIndexId = table.Column<Guid>(type: "uuid", nullable: true),
                OwnerIndexAdopted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_widget_repositories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "workflow_enabled_states",
            schema: "automation",
            columns: table => new
            {
                workflow_id = table.Column<Guid>(type: "uuid", nullable: false),
                is_enabled = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workflow_enabled_states", x => x.workflow_id);
            });

        migrationBuilder.CreateTable(
            name: "workload_commands",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                CorrelationId = table.Column<Guid>(type: "uuid", nullable: false),
                PayloadJson = table.Column<string>(type: "jsonb", nullable: true),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DeliverByUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RespondedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ResponseJson = table.Column<string>(type: "jsonb", nullable: true),
                Error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                ErrorCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                SentToSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                Version = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_commands", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "workload_session_diagnostics",
            schema: "integration",
            columns: table => new
            {
                InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                LastAttemptState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastAttemptDetail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                LastDisconnectCause = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastDisconnectAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDisconnectDetail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_session_diagnostics", x => x.InstanceId);
            });

        migrationBuilder.CreateTable(
            name: "workload_settings",
            schema: "integration",
            columns: table => new
            {
                feature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_settings", x => x.feature);
            });

        migrationBuilder.CreateTable(
            name: "workload_tokens",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "char(64)", maxLength: 64, nullable: false),
                Prefix = table.Column<string>(type: "char(8)", maxLength: 8, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workload_tokens", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "blueprint_cache_entries",
            schema: "blueprints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                BlueprintId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Checksum = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                IsTampered = table.Column<bool>(type: "boolean", nullable: false),
                FetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blueprint_cache_entries", x => x.Id);
                table.ForeignKey(
                    name: "FK_blueprint_cache_entries_blueprint_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "blueprints",
                    principalTable: "blueprint_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "blueprint_installs",
            schema: "blueprints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                BlueprintSlug = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                InstalledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                InstalledByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                DeletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blueprint_installs", x => x.Id);
                table.ForeignKey(
                    name: "FK_blueprint_installs_blueprint_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "blueprints",
                    principalTable: "blueprint_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "blueprint_repository_release_staging",
            schema: "blueprints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                BlueprintId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Checksum = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                IsTampered = table.Column<bool>(type: "boolean", nullable: false),
                FetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blueprint_repository_release_staging", x => x.Id);
                table.ForeignKey(
                    name: "FK_blueprint_repository_release_staging_blueprint_repositories~",
                    column: x => x.RepositoryId,
                    principalSchema: "blueprints",
                    principalTable: "blueprint_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "rooms",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                Icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_rooms", x => x.Id);
                table.ForeignKey(
                    name: "FK_rooms_homes_HomeId",
                    column: x => x.HomeId,
                    principalSchema: "core",
                    principalTable: "homes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "object_storage_migration_objects",
            schema: "core",
            columns: table => new
            {
                migration_id = table.Column<Guid>(type: "uuid", nullable: false),
                @namespace = table.Column<string>(name: "namespace", type: "text", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                sensitive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                size = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                copied = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_object_storage_migration_objects", x => new { x.migration_id, x.@namespace, x.key });
                table.ForeignKey(
                    name: "FK_object_storage_migration_objects_object_storage_migration_m~",
                    column: x => x.migration_id,
                    principalSchema: "core",
                    principalTable: "object_storage_migration",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "integration_statuses",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: true),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                HealthStatus = table.Column<int>(type: "integer", nullable: false),
                LastSuccessfulCheckAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_statuses", x => x.Id);
                table.ForeignKey(
                    name: "FK_integration_statuses_plugin_instances_plugin_instance_id",
                    column: x => x.plugin_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "oauth_client_tokens",
            schema: "integration",
            columns: table => new
            {
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                access_token_encrypted = table.Column<string>(type: "text", nullable: false),
                refresh_token_encrypted = table.Column<string>(type: "text", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                scope_space_separated = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_oauth_client_tokens", x => x.plugin_instance_id);
                table.ForeignKey(
                    name: "FK_oauth_client_tokens_plugin_instances_plugin_instance_id",
                    column: x => x.plugin_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "plugin_auto_update_subscriptions",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PluginTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                BaselineVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Mode = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastCheckedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastAppliedVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                PendingApprovalVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                PendingApprovalAnomaliesJson = table.Column<string>(type: "jsonb", nullable: true),
                PendingApprovalDetectedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AutoUpdateAttemptVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                AutoUpdateAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                AutoUpdateAttemptStartedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_auto_update_subscriptions", x => x.Id);
                table.ForeignKey(
                    name: "FK_plugin_auto_update_subscriptions_plugin_repositories_Reposi~",
                    column: x => x.RepositoryId,
                    principalSchema: "integration",
                    principalTable: "plugin_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "plugin_install_counts",
            schema: "integration",
            columns: table => new
            {
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_install_counts", x => new { x.RepositoryId, x.Version });
                table.ForeignKey(
                    name: "FK_plugin_install_counts_plugin_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "integration",
                    principalTable: "plugin_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "plugin_repository_releases",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ReleasedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                AssetDownloadUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                IsYanked = table.Column<bool>(type: "boolean", nullable: false),
                YankedByIndexId = table.Column<Guid>(type: "uuid", nullable: true),
                YankedForAllVersions = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                manifest_search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true, computedColumnSql: "to_tsvector(\n    'english',\n    COALESCE(\"ManifestJson\"->>'displayName', '') || ' ' ||\n    COALESCE(\"ManifestJson\"->>'description', '') || ' ' ||\n    COALESCE(\"ManifestJson\"->>'author', '') || ' ' ||\n    COALESCE(\"ManifestJson\"->>'pluginTypeId', '')\n)", stored: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_plugin_repository_releases", x => x.Id);
                table.ForeignKey(
                    name: "FK_plugin_repository_releases_plugin_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "integration",
                    principalTable: "plugin_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "resource_index_entries",
            schema: "integration",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                IndexId = table.Column<Guid>(type: "uuid", nullable: false),
                ResourceType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                ResourceId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Source = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                Repo = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                Ref = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Digest = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Yanked = table.Column<bool>(type: "boolean", nullable: false),
                Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                FetchedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_resource_index_entries", x => x.Id);
                table.ForeignKey(
                    name: "FK_resource_index_entries_resource_indexes_IndexId",
                    column: x => x.IndexId,
                    principalSchema: "integration",
                    principalTable: "resource_indexes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "role_permissions",
            schema: "auth",
            columns: table => new
            {
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_role_permissions", x => new { x.RoleId, x.PermissionId });
                table.ForeignKey(
                    name: "FK_role_permissions_permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalSchema: "auth",
                    principalTable: "permissions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_role_permissions_roles_RoleId",
                    column: x => x.RoleId,
                    principalSchema: "auth",
                    principalTable: "roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "tariff_components",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TariffPlanId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                ComponentType = table.Column<int>(type: "integer", nullable: false),
                UsageVariableName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                RateVariableName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                FixedValue = table.Column<double>(type: "double precision", nullable: true),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tariff_components", x => x.Id);
                table.ForeignKey(
                    name: "FK_tariff_components_tariff_plans_TariffPlanId",
                    column: x => x.TariffPlanId,
                    principalSchema: "utility",
                    principalTable: "tariff_plans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "tariff_formulas",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TariffPlanId = table.Column<Guid>(type: "uuid", nullable: false),
                VariableCostExpression = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                FixedCostExpression = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tariff_formulas", x => x.Id);
                table.ForeignKey(
                    name: "FK_tariff_formulas_tariff_plans_TariffPlanId",
                    column: x => x.TariffPlanId,
                    principalSchema: "utility",
                    principalTable: "tariff_plans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "tariff_variables",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TariffPlanId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                ConstantValue = table.Column<double>(type: "double precision", nullable: true),
                MappingConfigJson = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tariff_variables", x => x.Id);
                table.ForeignKey(
                    name: "FK_tariff_variables_tariff_plans_TariffPlanId",
                    column: x => x.TariffPlanId,
                    principalSchema: "utility",
                    principalTable: "tariff_plans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "alert_suppressions",
            schema: "core",
            columns: table => new
            {
                fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                severity = table.Column<int>(type: "integer", nullable: false),
                until_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                set_by = table.Column<Guid>(type: "uuid", nullable: true),
                set_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_alert_suppressions", x => new { x.fingerprint, x.mode });
                table.CheckConstraint("ck_alert_suppressions_severity", "severity BETWEEN 0 AND 3");
                table.CheckConstraint("ck_alert_suppressions_until", "mode IN ('Snoozed', 'Silenced') AND (mode = 'Snoozed') = (until_utc IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_alert_suppressions_plugin_instances_plugin_instance_id",
                    column: x => x.plugin_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_alert_suppressions_users_set_by",
                    column: x => x.set_by,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "alert_user_state",
            schema: "core",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                last_sign_in_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                previous_sign_in_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_alert_user_state", x => x.user_id);
                table.ForeignKey(
                    name: "FK_alert_user_state_users_user_id",
                    column: x => x.user_id,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "alerts",
            schema: "core",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                kind = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                parameters = table.Column<string>(type: "jsonb", nullable: false),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: true),
                severity = table.Column<int>(type: "integer", nullable: false),
                lifecycle = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                fix_hint = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                repair_flow_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                docs_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                metadata_json = table.Column<string>(type: "jsonb", nullable: true),
                active = table.Column<bool>(type: "boolean", nullable: false),
                state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                occurrence = table.Column<int>(type: "integer", nullable: false),
                occurrence_count = table.Column<int>(type: "integer", nullable: false),
                first_seen_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_seen_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                resolved_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                attention_epoch = table.Column<int>(type: "integer", nullable: false),
                attention_since_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                acknowledged_occurrence = table.Column<int>(type: "integer", nullable: true),
                acknowledged_severity = table.Column<int>(type: "integer", nullable: true),
                delivered_occurrence = table.Column<int>(type: "integer", nullable: true),
                delivered_severity = table.Column<int>(type: "integer", nullable: true),
                acknowledged_by = table.Column<Guid>(type: "uuid", nullable: true),
                acknowledged_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                subject_device_id = table.Column<string>(type: "text", nullable: true, computedColumnSql: "parameters ->> 'deviceId'", stored: true),
                subject_automation_id = table.Column<string>(type: "text", nullable: true, computedColumnSql: "parameters ->> 'automationId'", stored: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_alerts", x => x.id);
                table.CheckConstraint("ck_alerts_acknowledged_severity", "acknowledged_severity IS NULL OR acknowledged_severity BETWEEN 0 AND 3");
                table.CheckConstraint("ck_alerts_counts", "occurrence > 0 AND occurrence_count > 0 AND attention_epoch > 0");
                table.CheckConstraint("ck_alerts_delivered_severity", "delivered_severity IS NULL OR delivered_severity BETWEEN 0 AND 3");
                table.CheckConstraint("ck_alerts_lifecycle", "lifecycle IN ('Condition', 'Event')");
                table.CheckConstraint("ck_alerts_seen_order", "first_seen_at_utc <= last_seen_at_utc");
                table.CheckConstraint("ck_alerts_severity", "severity BETWEEN 0 AND 3");
                table.CheckConstraint("ck_alerts_state", "state IN ('Open', 'Resolved')");
                table.ForeignKey(
                    name: "FK_alerts_plugin_instances_plugin_instance_id",
                    column: x => x.plugin_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_alerts_users_acknowledged_by",
                    column: x => x.acknowledged_by,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "automation_folders",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Color = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_automation_folders", x => x.Id);
                table.ForeignKey(
                    name: "FK_automation_folders_users_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "external_identity_links",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Issuer = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                ProviderName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                LinkedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_external_identity_links", x => x.Id);
                table.ForeignKey(
                    name: "FK_external_identity_links_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "geofences",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Latitude = table.Column<double>(type: "double precision", nullable: false),
                Longitude = table.Column<double>(type: "double precision", nullable: false),
                RadiusMeters = table.Column<double>(type: "double precision", nullable: false),
                MinLatitude = table.Column<double>(type: "double precision", nullable: false),
                MaxLatitude = table.Column<double>(type: "double precision", nullable: false),
                MinLongitude = table.Column<double>(type: "double precision", nullable: false),
                MaxLongitude = table.Column<double>(type: "double precision", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_geofences", x => x.Id);
                table.ForeignKey(
                    name: "FK_geofences_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "local_credentials",
            schema: "auth",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                PasswordHash = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                IsBootstrapCredential = table.Column<bool>(type: "boolean", nullable: false),
                MustChangePassword = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PasswordChangedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_local_credentials", x => x.UserId);
                table.ForeignKey(
                    name: "FK_local_credentials_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "personal_access_tokens",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                TokenHash = table.Column<string>(type: "char(64)", maxLength: 64, nullable: false),
                Prefix = table.Column<string>(type: "char(8)", maxLength: 8, nullable: false),
                ScopesJson = table.Column<string>(type: "jsonb", nullable: true),
                IpAllowlistJson = table.Column<string>(type: "jsonb", nullable: true),
                Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_personal_access_tokens", x => x.Id);
                table.CheckConstraint("CK_personal_access_tokens_ip_allowlist_shape", "\"IpAllowlistJson\" IS NULL OR (jsonb_typeof(\"IpAllowlistJson\") = 'array' AND jsonb_array_length(\"IpAllowlistJson\") > 0)");
                table.CheckConstraint("CK_personal_access_tokens_scopes_shape", "\"ScopesJson\" IS NULL OR (jsonb_typeof(\"ScopesJson\") = 'object' AND \"ScopesJson\" ? 'permissions' AND jsonb_typeof(\"ScopesJson\" -> 'permissions') = 'array' AND \"ScopesJson\" ? 'devices' AND jsonb_typeof(\"ScopesJson\" -> 'devices') = 'object' AND (\"ScopesJson\" -> 'devices') ? 'mode' AND jsonb_typeof((\"ScopesJson\" -> 'devices') -> 'mode') = 'string' AND ((\"ScopesJson\" -> 'devices') ->> 'mode') IN ('all','groups','devices'))");
                table.ForeignKey(
                    name: "FK_personal_access_tokens_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "refresh_tokens",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenFamilyId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevocationReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ReplacedByTokenId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_refresh_tokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_refresh_tokens_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "scenes",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Color = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                BypassExecutorPermissions = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastActivatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scenes", x => x.Id);
                table.ForeignKey(
                    name: "FK_scenes_users_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "user_backup_codes",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                CodesJson = table.Column<string>(type: "jsonb", nullable: false),
                GeneratedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_backup_codes", x => x.Id);
                table.ForeignKey(
                    name: "FK_user_backup_codes_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_locations",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RecordedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Latitude = table.Column<double>(type: "double precision", nullable: false),
                Longitude = table.Column<double>(type: "double precision", nullable: false),
                Altitude = table.Column<double>(type: "double precision", nullable: true),
                Accuracy = table.Column<double>(type: "double precision", nullable: true),
                Speed = table.Column<double>(type: "double precision", nullable: true),
                Heading = table.Column<double>(type: "double precision", nullable: true),
                DeviceKind = table.Column<int>(type: "integer", nullable: false),
                ReporterLabel = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_locations", x => new { x.RecordedAtUtc, x.Id });
                table.ForeignKey(
                    name: "FK_user_locations_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_pinned_dashboards",
            schema: "dashboard",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                SharedDashboardId = table.Column<Guid>(type: "uuid", nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_pinned_dashboards", x => new { x.UserId, x.SharedDashboardId });
                table.ForeignKey(
                    name: "FK_user_pinned_dashboards_shared_dashboards_SharedDashboardId",
                    column: x => x.SharedDashboardId,
                    principalSchema: "dashboard",
                    principalTable: "shared_dashboards",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_user_pinned_dashboards_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_preferences",
            schema: "auth",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                favorite_device_ids = table.Column<string>(type: "jsonb", nullable: false),
                custom_properties = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_preferences", x => x.UserId);
                table.ForeignKey(
                    name: "FK_user_preferences_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_push_devices",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Platform = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Token = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_push_devices", x => x.Id);
                table.ForeignKey(
                    name: "FK_user_push_devices_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_roles",
            schema: "auth",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                AssignedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_roles", x => new { x.UserId, x.RoleId });
                table.ForeignKey(
                    name: "FK_user_roles_roles_RoleId",
                    column: x => x.RoleId,
                    principalSchema: "auth",
                    principalTable: "roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_user_roles_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_totp_enrollments",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                SecretCiphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                EnrolledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastUsedStepCounter = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_totp_enrollments", x => x.Id);
                table.ForeignKey(
                    name: "FK_user_totp_enrollments_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "user_webauthn_credentials",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                CredentialId = table.Column<byte[]>(type: "bytea", nullable: false),
                PublicKey = table.Column<byte[]>(type: "bytea", nullable: false),
                SignCount = table.Column<long>(type: "bigint", nullable: false),
                AaGuid = table.Column<Guid>(type: "uuid", nullable: true),
                TransportsJson = table.Column<string>(type: "jsonb", nullable: false),
                FriendlyName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                AttestationFormat = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                UserVerified = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_webauthn_credentials", x => x.Id);
                table.ForeignKey(
                    name: "FK_user_webauthn_credentials_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "widget_cache_entries",
            schema: "widgets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                WidgetId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Checksum = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                IsTampered = table.Column<bool>(type: "boolean", nullable: false),
                FetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_widget_cache_entries", x => x.Id);
                table.ForeignKey(
                    name: "FK_widget_cache_entries_widget_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "widgets",
                    principalTable: "widget_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "widget_installations",
            schema: "widgets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                WidgetId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                InstalledVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PinnedToVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                InstalledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                InstalledByUserId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_widget_installations", x => x.Id);
                table.ForeignKey(
                    name: "FK_widget_installations_widget_repositories_RepositoryId",
                    column: x => x.RepositoryId,
                    principalSchema: "widgets",
                    principalTable: "widget_repositories",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "logical_devices",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                FriendlyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                friendly_name_user_set = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                RoomId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                FailoverPolicy = table.Column<int>(type: "integer", nullable: false),
                LastActiveSourceId = table.Column<Guid>(type: "uuid", nullable: true),
                retired_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                replaced_by_device_id = table.Column<Guid>(type: "uuid", nullable: true),
                rehomed_source_id = table.Column<Guid>(type: "uuid", nullable: true),
                critical_capability_keys_json = table.Column<string>(type: "jsonb", nullable: true),
                basic_tile_preferences = table.Column<string>(type: "jsonb", nullable: true),
                exclude_from_average_temperature = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                freshness_ttl_seconds_override = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_logical_devices", x => x.Id);
                table.CheckConstraint("ck_logical_devices_retirement", "retired_at_utc IS NOT NULL OR (replaced_by_device_id IS NULL AND rehomed_source_id IS NULL)");
                table.ForeignKey(
                    name: "FK_logical_devices_rooms_RoomId",
                    column: x => x.RoomId,
                    principalSchema: "core",
                    principalTable: "rooms",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "scheduled_coefficient_rules",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TariffVariableId = table.Column<Guid>(type: "uuid", nullable: false),
                Priority = table.Column<int>(type: "integer", nullable: false),
                DaysOfWeek = table.Column<byte>(type: "smallint", nullable: false),
                StartTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                EndTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                Value = table.Column<double>(type: "double precision", nullable: false),
                ValidFrom = table.Column<DateOnly>(type: "date", nullable: true),
                ValidTo = table.Column<DateOnly>(type: "date", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scheduled_coefficient_rules", x => x.Id);
                table.ForeignKey(
                    name: "FK_scheduled_coefficient_rules_tariff_variables_TariffVariable~",
                    column: x => x.TariffVariableId,
                    principalSchema: "utility",
                    principalTable: "tariff_variables",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "alert_delivery_outbox",
            schema: "core",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                alert_id = table.Column<Guid>(type: "uuid", nullable: false),
                fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                occurrence = table.Column<int>(type: "integer", nullable: false),
                severity = table.Column<int>(type: "integer", nullable: false),
                sink_instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                level = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                next_attempt_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                claim_token = table.Column<Guid>(type: "uuid", nullable: true),
                claimed_until_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                completed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_alert_delivery_outbox", x => x.id);
                table.CheckConstraint("ck_alert_delivery_outbox_severity", "severity BETWEEN 0 AND 3");
                table.CheckConstraint("ck_alert_delivery_outbox_state", "state IN ('Pending', 'Sent', 'Failed', 'Skipped', 'Superseded')");
                table.ForeignKey(
                    name: "FK_alert_delivery_outbox_alerts_alert_id",
                    column: x => x.alert_id,
                    principalSchema: "core",
                    principalTable: "alerts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_alert_delivery_outbox_plugin_instances_sink_instance_id",
                    column: x => x.sink_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "alert_user_dismissals",
            schema: "core",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                alert_id = table.Column<Guid>(type: "uuid", nullable: false),
                attention_epoch = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_alert_user_dismissals", x => new { x.user_id, x.alert_id, x.attention_epoch });
                table.ForeignKey(
                    name: "FK_alert_user_dismissals_alerts_alert_id",
                    column: x => x.alert_id,
                    principalSchema: "core",
                    principalTable: "alerts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_alert_user_dismissals_users_user_id",
                    column: x => x.user_id,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "automations",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                FolderId = table.Column<Guid>(type: "uuid", nullable: true),
                WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                InputParametersJson = table.Column<string>(type: "text", nullable: true),
                InputsBaselineJson = table.Column<string>(type: "text", nullable: true),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                ModelDisabledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DisabledReason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                DisabledDetail = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                EnabledBeforeModelDisable = table.Column<bool>(type: "boolean", nullable: true),
                ModelResumeEligible = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                IsDebugMode = table.Column<bool>(type: "boolean", nullable: false),
                TriggerMatchMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "Any"),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_automations", x => x.Id);
                table.ForeignKey(
                    name: "FK_automations_automation_folders_FolderId",
                    column: x => x.FolderId,
                    principalSchema: "automation",
                    principalTable: "automation_folders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_automations_users_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "scene_access_overrides",
            schema: "auth",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                scene_id = table.Column<Guid>(type: "uuid", nullable: false),
                Mode = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scene_access_overrides", x => new { x.UserId, x.scene_id });
                table.ForeignKey(
                    name: "FK_scene_access_overrides_scenes_scene_id",
                    column: x => x.scene_id,
                    principalSchema: "automation",
                    principalTable: "scenes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_scene_access_overrides_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "scene_access_time_windows",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                scene_id = table.Column<Guid>(type: "uuid", nullable: false),
                DayOfWeek = table.Column<int>(type: "integer", nullable: false),
                StartTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                EndTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scene_access_time_windows", x => x.Id);
                table.ForeignKey(
                    name: "FK_scene_access_time_windows_scenes_scene_id",
                    column: x => x.scene_id,
                    principalSchema: "automation",
                    principalTable: "scenes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_scene_access_time_windows_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "scene_bridge_exposure",
            schema: "integration",
            columns: table => new
            {
                scene_id = table.Column<Guid>(type: "uuid", nullable: false),
                is_exposed = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scene_bridge_exposure", x => x.scene_id);
                table.ForeignKey(
                    name: "FK_scene_bridge_exposure_scenes_scene_id",
                    column: x => x.scene_id,
                    principalSchema: "automation",
                    principalTable: "scenes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "scene_device_actions",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SceneId = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                CapabilityKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                TargetValueJson = table.Column<string>(type: "jsonb", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_scene_device_actions", x => x.Id);
                table.ForeignKey(
                    name: "FK_scene_device_actions_scenes_SceneId",
                    column: x => x.SceneId,
                    principalSchema: "automation",
                    principalTable: "scenes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "baby_monitor_profiles",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                CameraDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                SoundClasses = table.Column<string[]>(type: "text[]", nullable: false),
                SoundSensitivity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                SoundOverrideCount = table.Column<int>(type: "integer", nullable: true),
                SoundOverrideWindowSeconds = table.Column<int>(type: "integer", nullable: true),
                SoundOverrideMinConfidence = table.Column<double>(type: "double precision", nullable: true),
                MotionEnabled = table.Column<bool>(type: "boolean", nullable: false),
                MotionMinSeconds = table.Column<int>(type: "integer", nullable: false),
                QuietMinutes = table.Column<int>(type: "integer", nullable: false),
                ReminderMinutes = table.Column<int>(type: "integer", nullable: true),
                Version = table.Column<int>(type: "integer", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_baby_monitor_profiles", x => x.Id);
                table.ForeignKey(
                    name: "FK_baby_monitor_profiles_logical_devices_CameraDeviceId",
                    column: x => x.CameraDeviceId,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "device_access_overrides",
            schema: "auth",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                Mode = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_access_overrides", x => new { x.UserId, x.logical_device_id });
                table.ForeignKey(
                    name: "FK_device_access_overrides_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_device_access_overrides_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_access_time_windows",
            schema: "auth",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                DayOfWeek = table.Column<int>(type: "integer", nullable: false),
                StartTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                EndTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_access_time_windows", x => x.Id);
                table.ForeignKey(
                    name: "FK_device_access_time_windows_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_device_access_time_windows_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_area_labels",
            schema: "core",
            columns: table => new
            {
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                AreaId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_area_labels", x => new { x.logical_device_id, x.AreaId });
                table.ForeignKey(
                    name: "FK_device_area_labels_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_capabilities",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                CapabilityKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                FriendlyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                IsControllable = table.Column<bool>(type: "boolean", nullable: false),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                AllowedValuesJson = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_capabilities", x => x.Id);
                table.ForeignKey(
                    name: "FK_device_capabilities_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_channel_labels",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                CapabilityKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ChannelIndex = table.Column<int>(type: "integer", nullable: false),
                FriendlyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_channel_labels", x => x.Id);
                table.ForeignKey(
                    name: "FK_device_channel_labels_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_cloud_exposure",
            schema: "integration",
            columns: table => new
            {
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                plugin_instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                metadata_json = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                updated_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_cloud_exposure", x => x.logical_device_id);
                table.ForeignKey(
                    name: "FK_device_cloud_exposure_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_device_cloud_exposure_plugin_instances_plugin_instance_id",
                    column: x => x.plugin_instance_id,
                    principalSchema: "integration",
                    principalTable: "plugin_instances",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "device_model_findings",
            schema: "core",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<Guid>(type: "uuid", nullable: false),
                object_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                object_id = table.Column<Guid>(type: "uuid", nullable: false),
                reference = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                code = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                message = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                model_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                cleared_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                channel_label = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_model_findings", x => x.id);
                table.ForeignKey(
                    name: "FK_device_model_findings_logical_devices_device_id",
                    column: x => x.device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_sources",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LogicalDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                PluginInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                ExternalId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DeviceType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                FirmwareVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Health = table.Column<int>(type: "integer", nullable: false),
                OfflineByHost = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                LastSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Priority = table.Column<int>(type: "integer", nullable: false),
                ReportedName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                FriendlyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ChannelLabelsJson = table.Column<string>(type: "jsonb", nullable: true),
                Capabilities = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_sources", x => x.Id);
                table.ForeignKey(
                    name: "FK_device_sources_logical_devices_LogicalDeviceId",
                    column: x => x.LogicalDeviceId,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "helpers",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Type = table.Column<int>(type: "integer", nullable: false),
                Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                ValueJson = table.Column<string>(type: "text", nullable: false),
                ConfigJson = table.Column<string>(type: "jsonb", nullable: false),
                ExpressionBody = table.Column<string>(type: "text", nullable: true),
                ResultType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                EvaluationDebounceMs = table.Column<int>(type: "integer", nullable: false),
                LastEvaluationStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                LastEvaluationDetail = table.Column<string>(type: "text", nullable: true),
                LastEvaluationStatusChangedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AttachedToLogicalDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_helpers", x => x.Id);
                table.ForeignKey(
                    name: "FK_helpers_logical_devices_AttachedToLogicalDeviceId",
                    column: x => x.AttachedToLogicalDeviceId,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_helpers_users_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "user_presence_devices",
            schema: "core",
            columns: table => new
            {
                LogicalDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceKind = table.Column<int>(type: "integer", nullable: false),
                ReporterLabel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_user_presence_devices", x => x.LogicalDeviceId);
                table.ForeignKey(
                    name: "FK_user_presence_devices_logical_devices_LogicalDeviceId",
                    column: x => x.LogicalDeviceId,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "utility_meters",
            schema: "utility",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                UtilityType = table.Column<int>(type: "integer", nullable: false),
                SourceDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceProperty = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                MeasurementKind = table.Column<int>(type: "integer", nullable: false),
                LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                ParentMeterId = table.Column<Guid>(type: "uuid", nullable: true),
                IncludeInCalculations = table.Column<bool>(type: "boolean", nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_utility_meters", x => x.Id);
                table.ForeignKey(
                    name: "FK_utility_meters_logical_devices_SourceDeviceId",
                    column: x => x.SourceDeviceId,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_utility_meters_rooms_LocationId",
                    column: x => x.LocationId,
                    principalSchema: "core",
                    principalTable: "rooms",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_utility_meters_utility_meters_ParentMeterId",
                    column: x => x.ParentMeterId,
                    principalSchema: "utility",
                    principalTable: "utility_meters",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "automation_triggers",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AutomationId = table.Column<Guid>(type: "uuid", nullable: false),
                TriggerTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ConfigurationJson = table.Column<string>(type: "jsonb", nullable: false),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_automation_triggers", x => x.Id);
                table.ForeignKey(
                    name: "FK_automation_triggers_automations_AutomationId",
                    column: x => x.AutomationId,
                    principalSchema: "automation",
                    principalTable: "automations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "baby_monitor_profile_members",
            schema: "core",
            columns: table => new
            {
                ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_baby_monitor_profile_members", x => new { x.ProfileId, x.UserId });
                table.ForeignKey(
                    name: "FK_baby_monitor_profile_members_baby_monitor_profiles_ProfileId",
                    column: x => x.ProfileId,
                    principalSchema: "core",
                    principalTable: "baby_monitor_profiles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_baby_monitor_profile_members_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "auth",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_command_logs",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                logical_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                device_source_id = table.Column<Guid>(type: "uuid", nullable: true),
                RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                CommandName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PayloadJson = table.Column<string>(type: "jsonb", nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false),
                FailureReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_command_logs", x => x.Id);
                table.ForeignKey(
                    name: "FK_device_command_logs_device_sources_device_source_id",
                    column: x => x.device_source_id,
                    principalSchema: "core",
                    principalTable: "device_sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_device_command_logs_logical_devices_logical_device_id",
                    column: x => x.logical_device_id,
                    principalSchema: "core",
                    principalTable: "logical_devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "device_current_states",
            schema: "core",
            columns: table => new
            {
                device_source_id = table.Column<Guid>(type: "uuid", nullable: false),
                raw_payload_json = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                typed_state_json = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                capability_descriptor_json = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                CapturedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                source_observed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                state_version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_device_current_states", x => x.device_source_id);
                table.ForeignKey(
                    name: "FK_device_current_states_device_sources_device_source_id",
                    column: x => x.device_source_id,
                    principalSchema: "core",
                    principalTable: "device_sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "helper_expression_dependencies",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                HelperId = table.Column<Guid>(type: "uuid", nullable: false),
                DependencyKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_helper_expression_dependencies", x => x.Id);
                table.ForeignKey(
                    name: "FK_helper_expression_dependencies_helpers_HelperId",
                    column: x => x.HelperId,
                    principalSchema: "automation",
                    principalTable: "helpers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.InsertData(
            schema: "bootstrap",
            table: "boot_state",
            columns: new[] { "Singleton", "LastFailureReason", "LastFailureUtc", "LastSuccessfulBootUtc" },
            values: new object[] { true, null, null, null });

        migrationBuilder.InsertData(
            schema: "core",
            table: "homes",
            columns: new[] { "Id", "CreatedAtUtc", "currency", "Latitude", "locale", "Longitude", "Name", "RadiusMeters", "time_zone_id" },
            values: new object[] { new Guid("7f08c0fd-19e7-4674-8fb8-7a261f4fb250"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null, null, null, null, "Primary Home", 100.0, "Etc/UTC" });

        migrationBuilder.InsertData(
            schema: "integration",
            table: "integration_statuses",
            columns: new[] { "Id", "HealthStatus", "Kind", "LastSuccessfulCheckAtUtc", "Message", "plugin_instance_id" },
            values: new object[] { new Guid("8e7f0169-5b74-41b1-88b5-b3a2716a8b87"), 4, 2, null, "Not configured", null });

        migrationBuilder.InsertData(
            schema: "auth",
            table: "permissions",
            columns: new[] { "Id", "Code", "Description", "DisplayName", "IsSystem" },
            values: new object[,]
            {
                { new Guid("1dbf2488-5bf7-48ea-90b6-738cae53e5b8"), "integrations.manage", "Allows configuring integrations.", "Manage integrations", true },
                { new Guid("26cf5fbb-8e73-4b13-9b63-2e4c9878d33d"), "devices.manage", "Allows updating device metadata and assignments.", "Manage devices", true },
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), "devices.control", "Allows sending commands to devices.", "Control devices", true },
                { new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"), "workflows.versions.rollback", "Allows rolling back workflows to previous versions.", "Rollback workflow versions", true },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), "devices.view", "Allows viewing devices and their current state.", "View devices", true },
                { new Guid("530f9395-e346-465b-9747-9e6da27b5cae"), "permissions.view", "Allows viewing available permissions.", "View permissions", true },
                { new Guid("6e0f1c2d-8a3b-4c5d-9e6f-0a1b2c3d4e5f"), "geofences.manage", "Allows viewing, creating, editing, and deleting geofences — the named places presence triggers fire on.", "Manage geofences", true },
                { new Guid("78400efc-d54d-469a-af53-a09fe8f76c18"), "users.manage", "Allows managing users.", "Manage users", true },
                { new Guid("7a1b2c3d-9e4f-4a6b-8c5d-1e2f3a4b5c6d"), "geofences.view", "Allows seeing the household's geofences — the named places presence triggers fire on. Required to read them anywhere: the map, the dashboard map widget, and the geofence-trigger picker.", "View geofences", true },
                { new Guid("9a44a16a-6a3a-4cd0-8c83-7e5fb7c20cf5"), "integrations.read", "Allows browsing the plugin marketplace (read-only). Installing still requires Manage integrations.", "Browse marketplace", true },
                { new Guid("a2c3d4e5-f6a7-48b9-0123-456789abcdef"), "automations.manage", "Allows creating, editing, and managing automations and workflows.", "Manage automations", true },
                { new Guid("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0"), "dashboards.view", "Allows viewing shared dashboards and pinning them.", "View shared dashboards", true },
                { new Guid("b1b62dc1-a666-49c0-b4eb-8f987ec921bb"), "rooms.manage", "Allows creating, updating and deleting rooms.", "Manage rooms", true },
                { new Guid("b3d4e5f6-a7b8-49c0-1234-567890abcdef"), "scenes.manage", "Allows creating, editing, and managing scenes.", "Manage scenes", true },
                { new Guid("b6c7d8e9-f0a1-42f3-b4c5-d6e7f8a9b0c1"), "dashboards.manage", "Allows publishing and managing shared dashboards.", "Manage shared dashboards", true },
                { new Guid("b9615f65-70b6-4899-bb5b-e2fcf2dd878e"), "roles.manage", "Allows managing roles.", "Manage roles", true },
                { new Guid("c4e5f6a7-b8c9-40d1-2345-678901abcdef"), "home.manage", "Allows managing home metadata and location.", "Manage home", true },
                { new Guid("c7d8e9fa-a1b2-43f4-c5d6-e7f8a9b0c1d2"), "notifications.send", "Allows sending notifications from workflows and UI manually.", "Send notifications", true },
                { new Guid("d5f6a7b8-c9d0-40e1-b234-678901abcdef"), "utility.view", "Allows viewing utility consumption and cost estimates.", "View utility usage and costs", true },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), "rooms.view", "Allows viewing rooms.", "View rooms", true },
                { new Guid("d8e9faab-b2c3-44f5-d6e7-f8a9b0c1d2e3"), "blueprints.repositories.manage", "Allows adding, removing, configuring, and syncing blueprint repositories.", "Manage blueprint repositories", true },
                { new Guid("e6f7a8b9-d0e1-41f2-c345-789012abcdef"), "utility.manage", "Allows managing utility meters, tariff plans, and cost formulas.", "Manage utility meters and tariffs", true },
                { new Guid("e9faabbc-c3d4-45f6-e7f8-a9b0c1d2e3f4"), "blueprints.install", "Allows browsing and installing workflow blueprints.", "Install blueprints", true },
                { new Guid("f5ed3182-97af-4a2d-9f64-eb22f628547f"), "audit.view", "Allows viewing audit entries.", "View audit log", true }
            });

        migrationBuilder.InsertData(
            schema: "integration",
            table: "plugin_instances",
            columns: new[] { "Id", "ConfigRevision", "CreatedAtUtc", "deleting_since_utc", "deletion_cause", "deletion_holder", "DisplayName", "IsEnabled", "PluginTypeId", "sensitive_field_names_json", "UpdatedAtUtc", "VerifyingPublicKeyEd25519" },
            values: new object[] { new Guid("5751e300-0000-4000-8000-000000000001"), 0L, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null, null, null, "System", true, "system", null, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null });

        migrationBuilder.InsertData(
            schema: "auth",
            table: "roles",
            columns: new[] { "Id", "Description", "IsSystem", "Name", "NormalizedName" },
            values: new object[,]
            {
                { new Guid("0accddff-e5f6-47f8-a9b0-c1d2e3f4a5b6"), "Limited access: can view and control specific devices. Typically used with time windows.", false, "Guest", "GUEST" },
                { new Guid("0c8ca74a-5230-47d4-9e4a-71f396f3fe40"), "Default room and device access for household members.", false, "Household Member", "HOUSEHOLD MEMBER" },
                { new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7"), "Full household administration rights.", true, "Administrator", "ADMINISTRATOR" },
                { new Guid("d8e9fabc-b2c3-44f5-d6e7-f8a9b0c1d2e3"), "Can view rooms, devices, and shared dashboards. No control permissions.", false, "Read-only Viewer", "READ-ONLY VIEWER" },
                { new Guid("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4"), "Can view and control devices, use scenes, and view dashboards.", false, "Family Member", "FAMILY MEMBER" },
                { new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5"), "Can manage automations, dashboards, and utilities in addition to Family Member permissions.", false, "Power User", "POWER USER" }
            });

        migrationBuilder.InsertData(
            schema: "integration",
            table: "trusted_signing_keys",
            columns: new[] { "Id", "Note", "PublicKeyEd25519", "RevokedAtUtc", "RevokedByUserId", "SignedByIdentifier", "TrustedAtUtc", "TrustedByUserId" },
            values: new object[] { new Guid("0ff1c1a1-0000-4000-8000-000000000002"), "Official Reeve publisher, shipped with the host", "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=", null, null, "reeve", new DateTimeOffset(new DateTime(2026, 11, 15, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), new Guid("0ff1c1a1-0000-4000-8000-0000000000b1") });

        migrationBuilder.InsertData(
            schema: "auth",
            table: "role_permissions",
            columns: new[] { "PermissionId", "RoleId" },
            values: new object[,]
            {
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), new Guid("0accddff-e5f6-47f8-a9b0-c1d2e3f4a5b6") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("0accddff-e5f6-47f8-a9b0-c1d2e3f4a5b6") },
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), new Guid("0c8ca74a-5230-47d4-9e4a-71f396f3fe40") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("0c8ca74a-5230-47d4-9e4a-71f396f3fe40") },
                { new Guid("d5f6a7b8-c9d0-40e1-b234-678901abcdef"), new Guid("0c8ca74a-5230-47d4-9e4a-71f396f3fe40") },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), new Guid("0c8ca74a-5230-47d4-9e4a-71f396f3fe40") },
                { new Guid("1dbf2488-5bf7-48ea-90b6-738cae53e5b8"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("26cf5fbb-8e73-4b13-9b63-2e4c9878d33d"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("530f9395-e346-465b-9747-9e6da27b5cae"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("6e0f1c2d-8a3b-4c5d-9e6f-0a1b2c3d4e5f"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("78400efc-d54d-469a-af53-a09fe8f76c18"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("7a1b2c3d-9e4f-4a6b-8c5d-1e2f3a4b5c6d"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("9a44a16a-6a3a-4cd0-8c83-7e5fb7c20cf5"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("a2c3d4e5-f6a7-48b9-0123-456789abcdef"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("b1b62dc1-a666-49c0-b4eb-8f987ec921bb"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("b3d4e5f6-a7b8-49c0-1234-567890abcdef"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("b6c7d8e9-f0a1-42f3-b4c5-d6e7f8a9b0c1"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("b9615f65-70b6-4899-bb5b-e2fcf2dd878e"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("c4e5f6a7-b8c9-40d1-2345-678901abcdef"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("c7d8e9fa-a1b2-43f4-c5d6-e7f8a9b0c1d2"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("d5f6a7b8-c9d0-40e1-b234-678901abcdef"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("d8e9faab-b2c3-44f5-d6e7-f8a9b0c1d2e3"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("e6f7a8b9-d0e1-41f2-c345-789012abcdef"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("e9faabbc-c3d4-45f6-e7f8-a9b0c1d2e3f4"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("f5ed3182-97af-4a2d-9f64-eb22f628547f"), new Guid("8742995c-9e00-43f2-80ca-df6777a4ccf7") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("d8e9fabc-b2c3-44f5-d6e7-f8a9b0c1d2e3") },
                { new Guid("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0"), new Guid("d8e9fabc-b2c3-44f5-d6e7-f8a9b0c1d2e3") },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), new Guid("d8e9fabc-b2c3-44f5-d6e7-f8a9b0c1d2e3") },
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), new Guid("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4") },
                { new Guid("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0"), new Guid("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4") },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), new Guid("e9facbcd-c3d4-45f6-e7f8-a9b0c1d2e3f4") },
                { new Guid("27523570-e1d4-4e41-a514-eb552230c4aa"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("4caefe9b-e4d3-4c37-bad7-e3b2820b6c95"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("6e0f1c2d-8a3b-4c5d-9e6f-0a1b2c3d4e5f"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("7a1b2c3d-9e4f-4a6b-8c5d-1e2f3a4b5c6d"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("a2c3d4e5-f6a7-48b9-0123-456789abcdef"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("a5b6c7d8-e9f0-41f2-a3b4-c5d6e7f8a9b0"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("b3d4e5f6-a7b8-49c0-1234-567890abcdef"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("b6c7d8e9-f0a1-42f3-b4c5-d6e7f8a9b0c1"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("d5f6a7b8-c9d0-40e1-b234-678901abcdef"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("d8242203-af74-4bff-b94d-28dab245341a"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("e6f7a8b9-d0e1-41f2-c345-789012abcdef"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") },
                { new Guid("e9faabbc-c3d4-45f6-e7f8-a9b0c1d2e3f4"), new Guid("fabbccde-d4e5-46f7-f8a9-b0c1d2e3f4a5") }
            });

        migrationBuilder.CreateIndex(
            name: "ix_alert_delivery_outbox_completed",
            schema: "core",
            table: "alert_delivery_outbox",
            column: "completed_at_utc",
            filter: "state <> 'Pending'");

        migrationBuilder.CreateIndex(
            name: "ix_alert_delivery_outbox_pending",
            schema: "core",
            table: "alert_delivery_outbox",
            column: "next_attempt_at_utc",
            filter: "state = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "ix_alert_delivery_outbox_sink_instance",
            schema: "core",
            table: "alert_delivery_outbox",
            column: "sink_instance_id");

        migrationBuilder.CreateIndex(
            name: "ux_alert_delivery_outbox_alert_occurrence_severity_sink",
            schema: "core",
            table: "alert_delivery_outbox",
            columns: new[] { "alert_id", "occurrence", "severity", "sink_instance_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_alert_suppressions_expiry",
            schema: "core",
            table: "alert_suppressions",
            column: "until_utc",
            filter: "mode = 'Snoozed'");

        migrationBuilder.CreateIndex(
            name: "ix_alert_suppressions_plugin_instance",
            schema: "core",
            table: "alert_suppressions",
            column: "plugin_instance_id");

        migrationBuilder.CreateIndex(
            name: "IX_alert_suppressions_set_by",
            schema: "core",
            table: "alert_suppressions",
            column: "set_by");

        migrationBuilder.CreateIndex(
            name: "ix_alert_user_dismissals_alert",
            schema: "core",
            table: "alert_user_dismissals",
            column: "alert_id");

        migrationBuilder.CreateIndex(
            name: "IX_alerts_acknowledged_by",
            schema: "core",
            table: "alerts",
            column: "acknowledged_by");

        migrationBuilder.CreateIndex(
            name: "ix_alerts_plugin_instance",
            schema: "core",
            table: "alerts",
            column: "plugin_instance_id");

        migrationBuilder.CreateIndex(
            name: "ix_alerts_retention",
            schema: "core",
            table: "alerts",
            columns: new[] { "active", "last_seen_at_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_alerts_subject_automation",
            schema: "core",
            table: "alerts",
            column: "subject_automation_id",
            filter: "subject_automation_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ix_alerts_subject_device",
            schema: "core",
            table: "alerts",
            column: "subject_device_id",
            filter: "subject_device_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_alerts_fingerprint",
            schema: "core",
            table: "alerts",
            column: "fingerprint",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_applied_snapshot_versions_superseded_at_utc",
            schema: "core",
            table: "applied_snapshot_versions",
            column: "superseded_at_utc");

        migrationBuilder.CreateIndex(
            name: "idx_audit_entries_created_at_desc_event_type",
            schema: "integration",
            table: "audit_entries",
            columns: new[] { "CreatedAtUtc", "EventType" },
            descending: new[] { true, false });

        migrationBuilder.CreateIndex(
            name: "IX_audit_entries_CreatedAtUtc",
            schema: "integration",
            table: "audit_entries",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_audit_entries_UserId",
            schema: "integration",
            table: "audit_entries",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_automation_folders_CreatedByUserId",
            schema: "automation",
            table: "automation_folders",
            column: "CreatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_automation_triggers_AutomationId",
            schema: "automation",
            table: "automation_triggers",
            column: "AutomationId");

        migrationBuilder.CreateIndex(
            name: "IX_automations_CreatedByUserId",
            schema: "automation",
            table: "automations",
            column: "CreatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_automations_FolderId",
            schema: "automation",
            table: "automations",
            column: "FolderId");

        migrationBuilder.CreateIndex(
            name: "IX_automations_WorkflowId",
            schema: "automation",
            table: "automations",
            column: "WorkflowId");

        migrationBuilder.CreateIndex(
            name: "IX_baby_monitor_profile_members_UserId",
            schema: "core",
            table: "baby_monitor_profile_members",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_baby_monitor_profiles_CameraDeviceId",
            schema: "core",
            table: "baby_monitor_profiles",
            column: "CameraDeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_baby_monitor_profiles_Name",
            schema: "core",
            table: "baby_monitor_profiles",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_blocked_egress_event_host",
            schema: "integration",
            table: "blocked_egress_event",
            column: "host");

        migrationBuilder.CreateIndex(
            name: "ix_blocked_egress_event_last_seen_utc",
            schema: "integration",
            table: "blocked_egress_event",
            column: "last_seen_utc",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "ix_blocked_egress_event_reason",
            schema: "integration",
            table: "blocked_egress_event",
            column: "reason");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_cache_entries_RepositoryId_BlueprintId",
            schema: "blueprints",
            table: "blueprint_cache_entries",
            columns: new[] { "RepositoryId", "BlueprintId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_installations_RepositoryId_BlueprintId",
            schema: "blueprints",
            table: "blueprint_installations",
            columns: new[] { "RepositoryId", "BlueprintId" });

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_installations_Status",
            schema: "blueprints",
            table: "blueprint_installations",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_installations_WorkflowId",
            schema: "blueprints",
            table: "blueprint_installations",
            column: "WorkflowId");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_installs_IsDeleted",
            schema: "blueprints",
            table: "blueprint_installs",
            column: "IsDeleted");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_installs_RepositoryId_BlueprintSlug_InstalledAtUtc",
            schema: "blueprints",
            table: "blueprint_installs",
            columns: new[] { "RepositoryId", "BlueprintSlug", "InstalledAtUtc" },
            descending: new[] { false, false, true });

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_repositories_CredentialId",
            schema: "blueprints",
            table: "blueprint_repositories",
            column: "CredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_repositories_Enabled",
            schema: "blueprints",
            table: "blueprint_repositories",
            column: "Enabled");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_repositories_OwnerIndexId",
            schema: "blueprints",
            table: "blueprint_repositories",
            column: "OwnerIndexId");

        migrationBuilder.CreateIndex(
            name: "IX_blueprint_repository_release_staging_RepositoryId_Blueprint~",
            schema: "blueprints",
            table: "blueprint_repository_release_staging",
            columns: new[] { "RepositoryId", "BlueprintId" });

        migrationBuilder.CreateIndex(
            name: "IX_device_access_overrides_logical_device_id",
            schema: "auth",
            table: "device_access_overrides",
            column: "logical_device_id");

        migrationBuilder.CreateIndex(
            name: "IX_device_access_time_windows_logical_device_id",
            schema: "auth",
            table: "device_access_time_windows",
            column: "logical_device_id");

        migrationBuilder.CreateIndex(
            name: "IX_device_access_time_windows_UserId_logical_device_id",
            schema: "auth",
            table: "device_access_time_windows",
            columns: new[] { "UserId", "logical_device_id" });

        migrationBuilder.CreateIndex(
            name: "IX_device_capabilities_logical_device_id_CapabilityKey",
            schema: "core",
            table: "device_capabilities",
            columns: new[] { "logical_device_id", "CapabilityKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_device_channel_labels_logical_device_id_CapabilityKey_Chann~",
            schema: "core",
            table: "device_channel_labels",
            columns: new[] { "logical_device_id", "CapabilityKey", "ChannelIndex" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_device_cloud_exposure_plugin_instance_id",
            schema: "integration",
            table: "device_cloud_exposure",
            column: "plugin_instance_id");

        migrationBuilder.CreateIndex(
            name: "IX_device_command_logs_created_at_utc",
            schema: "core",
            table: "device_command_logs",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_device_command_logs_device_source_id",
            schema: "core",
            table: "device_command_logs",
            column: "device_source_id");

        migrationBuilder.CreateIndex(
            name: "IX_device_command_logs_logical_device_id_CreatedAtUtc",
            schema: "core",
            table: "device_command_logs",
            columns: new[] { "logical_device_id", "CreatedAtUtc" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_device_command_logs_pending_created_at_utc",
            schema: "core",
            table: "device_command_logs",
            column: "CreatedAtUtc",
            filter: "\"Status\" = 0");

        migrationBuilder.CreateIndex(
            name: "IX_device_event_logs_logical_device_id_OccurredAtUtc",
            schema: "telemetry",
            table: "device_event_logs",
            columns: new[] { "logical_device_id", "OccurredAtUtc" });

        migrationBuilder.CreateIndex(
            name: "ix_device_model_events_created",
            schema: "core",
            table: "device_model_events",
            column: "created_at");

        migrationBuilder.CreateIndex(
            name: "ix_device_model_events_device_created",
            schema: "core",
            table: "device_model_events",
            columns: new[] { "device_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_device_model_findings_active",
            schema: "core",
            table: "device_model_findings",
            columns: new[] { "device_id", "object_type", "object_id", "reference", "code" },
            unique: true,
            filter: "cleared_at IS NULL");

        migrationBuilder.CreateIndex(
            name: "ix_device_model_findings_object_active",
            schema: "core",
            table: "device_model_findings",
            columns: new[] { "object_type", "object_id" },
            filter: "cleared_at IS NULL");

        migrationBuilder.CreateIndex(
            name: "ix_device_model_jobs_claim",
            schema: "core",
            table: "device_model_jobs",
            columns: new[] { "state", "next_attempt_at", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ux_device_model_jobs_passthrough_open_device",
            schema: "core",
            table: "device_model_jobs",
            column: "device_id",
            unique: true,
            filter: "kind = 'revalidate' AND model_event_id IS NULL AND state = 'queued'");

        migrationBuilder.CreateIndex(
            name: "ux_device_model_jobs_redescribe_open_source",
            schema: "core",
            table: "device_model_jobs",
            column: "source_id",
            unique: true,
            filter: "kind = 'redescribe' AND state IN ('queued', 'running')");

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

        migrationBuilder.CreateIndex(
            name: "IX_device_sources_LogicalDeviceId",
            schema: "core",
            table: "device_sources",
            column: "LogicalDeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_device_sources_PluginInstanceId_ExternalId",
            schema: "core",
            table: "device_sources",
            columns: new[] { "PluginInstanceId", "ExternalId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_device_state_events_logical_device_id_OccurredAtUtc",
            schema: "telemetry",
            table: "device_state_events",
            columns: new[] { "logical_device_id", "OccurredAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_device_telemetry_device_metric_recorded_id",
            schema: "telemetry",
            table: "device_telemetry",
            columns: new[] { "logical_device_id", "MetricName", "RecordedAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_discovered_candidates_ExpiresAtUtc",
            schema: "discovery",
            table: "discovered_candidates",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_discovered_candidates_Type_DismissedAtUtc_ExpiresAtUtc",
            schema: "discovery",
            table: "discovered_candidates",
            columns: new[] { "Type", "DismissedAtUtc", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_discovered_candidates_Type_Identifier",
            schema: "discovery",
            table: "discovered_candidates",
            columns: new[] { "Type", "Identifier" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_egress_allowlist_entry_kind_pattern",
            schema: "integration",
            table: "egress_allowlist_entry",
            columns: new[] { "kind", "pattern" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_external_identity_links_Issuer_Subject",
            schema: "auth",
            table: "external_identity_links",
            columns: new[] { "Issuer", "Subject" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_external_identity_links_UserId",
            schema: "auth",
            table: "external_identity_links",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_geofences_UserId",
            schema: "core",
            table: "geofences",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_geofences_UserId_MinLatitude_MaxLatitude",
            schema: "core",
            table: "geofences",
            columns: new[] { "UserId", "MinLatitude", "MaxLatitude" });

        migrationBuilder.CreateIndex(
            name: "IX_geofences_UserId_MinLongitude_MaxLongitude",
            schema: "core",
            table: "geofences",
            columns: new[] { "UserId", "MinLongitude", "MaxLongitude" });

        migrationBuilder.CreateIndex(
            name: "IX_helper_expression_dependencies_HelperId",
            schema: "automation",
            table: "helper_expression_dependencies",
            column: "HelperId");

        migrationBuilder.CreateIndex(
            name: "IX_helper_expression_dependencies_key",
            schema: "automation",
            table: "helper_expression_dependencies",
            column: "DependencyKey");

        migrationBuilder.CreateIndex(
            name: "IX_helpers_CreatedByUserId",
            schema: "automation",
            table: "helpers",
            column: "CreatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_helpers_scope_name_attached",
            schema: "automation",
            table: "helpers",
            columns: new[] { "AttachedToLogicalDeviceId", "Name" },
            unique: true,
            filter: "\"AttachedToLogicalDeviceId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_helpers_scope_name_standalone",
            schema: "automation",
            table: "helpers",
            column: "Name",
            unique: true,
            filter: "\"AttachedToLogicalDeviceId\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_integration_events_IntegrationKind_OccurredAtUtc",
            schema: "telemetry",
            table: "integration_events",
            columns: new[] { "IntegrationKind", "OccurredAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_integration_events_plugin_instance_id_OccurredAtUtc",
            schema: "telemetry",
            table: "integration_events",
            columns: new[] { "plugin_instance_id", "OccurredAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_integration_settings_IntegrationKey_SettingKey",
            schema: "integration",
            table: "integration_settings",
            columns: new[] { "IntegrationKey", "SettingKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_integration_statuses_Kind",
            schema: "integration",
            table: "integration_statuses",
            column: "Kind",
            unique: true,
            filter: "\"Kind\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_integration_statuses_plugin_instance_id",
            schema: "integration",
            table: "integration_statuses",
            column: "plugin_instance_id",
            unique: true,
            filter: "plugin_instance_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_logical_devices_rehomed_source_id",
            schema: "core",
            table: "logical_devices",
            column: "rehomed_source_id",
            filter: "retired_at_utc IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_logical_devices_replaced_by_device_id",
            schema: "core",
            table: "logical_devices",
            column: "replaced_by_device_id",
            filter: "replaced_by_device_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_logical_devices_retired_at_utc",
            schema: "core",
            table: "logical_devices",
            column: "retired_at_utc",
            filter: "retired_at_utc IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_logical_devices_RoomId",
            schema: "core",
            table: "logical_devices",
            column: "RoomId");

        migrationBuilder.CreateIndex(
            name: "IX_merge_suggestions_pair_kind",
            schema: "core",
            table: "merge_suggestions",
            columns: new[] { "LeftLogicalDeviceId", "RightLogicalDeviceId", "MatchKind" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_node_hardware_inventory_NodeName",
            schema: "discovery",
            table: "node_hardware_inventory",
            column: "NodeName");

        migrationBuilder.CreateIndex(
            name: "IX_node_hardware_inventory_NodeName_DevicePath",
            schema: "discovery",
            table: "node_hardware_inventory",
            columns: new[] { "NodeName", "DevicePath" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_onboarding_sessions_principal_id_status",
            schema: "integration",
            table: "onboarding_sessions",
            columns: new[] { "PrincipalId", "Status" });

        migrationBuilder.CreateIndex(
            name: "ix_onboarding_sessions_status_commissioning_started_at_utc",
            schema: "integration",
            table: "onboarding_sessions",
            columns: new[] { "Status", "CommissioningStartedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "ix_onboarding_sessions_status_last_activity_at_utc",
            schema: "integration",
            table: "onboarding_sessions",
            columns: new[] { "Status", "LastActivityAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_permissions_Code",
            schema: "auth",
            table: "permissions",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_personal_access_tokens_token_hash",
            schema: "auth",
            table: "personal_access_tokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_personal_access_tokens_user_id_revoked_at_utc",
            schema: "auth",
            table: "personal_access_tokens",
            columns: new[] { "UserId", "RevokedAtUtc" });

        migrationBuilder.Sql(
            "CREATE UNIQUE INDEX \"IX_plugin_auto_update_subscriptions_PluginTypeId\" "
            + "ON integration.plugin_auto_update_subscriptions (lower(\"PluginTypeId\"));");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_auto_update_subscriptions_RepositoryId",
            schema: "integration",
            table: "plugin_auto_update_subscriptions",
            column: "RepositoryId");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_grants_RepositoryId_PluginTypeId",
            schema: "integration",
            table: "plugin_grants",
            columns: new[] { "RepositoryId", "PluginTypeId" },
            unique: true);

        migrationBuilder.Sql(
            "CREATE UNIQUE INDEX \"IX_plugin_installations_RepositoryId_PluginTypeId\" "
            + "ON integration.plugin_installations (\"RepositoryId\", lower(\"PluginTypeId\"));");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_repositories_CredentialId",
            schema: "integration",
            table: "plugin_repositories",
            column: "CredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_repositories_IsEnabled",
            schema: "integration",
            table: "plugin_repositories",
            column: "IsEnabled");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_repositories_OwnerIndexId",
            schema: "integration",
            table: "plugin_repositories",
            column: "OwnerIndexId");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_repositories_Slug",
            schema: "integration",
            table: "plugin_repositories",
            column: "Slug",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_plugin_repository_releases_manifest_search_vector",
            schema: "integration",
            table: "plugin_repository_releases",
            column: "manifest_search_vector")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_plugin_repository_releases_RepositoryId_Version",
            schema: "integration",
            table: "plugin_repository_releases",
            columns: new[] { "RepositoryId", "Version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_refresh_tokens_TokenHash",
            schema: "auth",
            table: "refresh_tokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_refresh_tokens_UserId_TokenFamilyId",
            schema: "auth",
            table: "refresh_tokens",
            columns: new[] { "UserId", "TokenFamilyId" });

        migrationBuilder.CreateIndex(
            name: "IX_repository_credentials_Host",
            schema: "integration",
            table: "repository_credentials",
            column: "Host");

        migrationBuilder.CreateIndex(
            name: "IX_resource_index_entries_IndexId_ResourceType_ResourceId",
            schema: "integration",
            table: "resource_index_entries",
            columns: new[] { "IndexId", "ResourceType", "ResourceId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_resource_index_entries_ResourceType_ResourceId",
            schema: "integration",
            table: "resource_index_entries",
            columns: new[] { "ResourceType", "ResourceId" });

        migrationBuilder.CreateIndex(
            name: "IX_resource_indexes_CredentialId",
            schema: "integration",
            table: "resource_indexes",
            column: "CredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_resource_indexes_Priority",
            schema: "integration",
            table: "resource_indexes",
            column: "Priority");

        migrationBuilder.CreateIndex(
            name: "IX_role_permissions_PermissionId",
            schema: "auth",
            table: "role_permissions",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_roles_NormalizedName",
            schema: "auth",
            table: "roles",
            column: "NormalizedName",
            unique: true);

        migrationBuilder.Sql(
            "CREATE UNIQUE INDEX \"IX_rooms_HomeId_Name\" ON core.rooms (\"HomeId\", lower(\"Name\" COLLATE pg_c_utf8));");

        migrationBuilder.CreateIndex(
            name: "IX_scene_access_overrides_scene_id",
            schema: "auth",
            table: "scene_access_overrides",
            column: "scene_id");

        migrationBuilder.CreateIndex(
            name: "IX_scene_access_time_windows_scene_id",
            schema: "auth",
            table: "scene_access_time_windows",
            column: "scene_id");

        migrationBuilder.CreateIndex(
            name: "IX_scene_access_time_windows_UserId_scene_id",
            schema: "auth",
            table: "scene_access_time_windows",
            columns: new[] { "UserId", "scene_id" });

        migrationBuilder.CreateIndex(
            name: "IX_scene_device_actions_logical_device_id",
            schema: "automation",
            table: "scene_device_actions",
            column: "logical_device_id");

        migrationBuilder.CreateIndex(
            name: "IX_scene_device_actions_SceneId",
            schema: "automation",
            table: "scene_device_actions",
            column: "SceneId");

        migrationBuilder.CreateIndex(
            name: "IX_scenes_CreatedByUserId",
            schema: "automation",
            table: "scenes",
            column: "CreatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_scenes_Name",
            schema: "automation",
            table: "scenes",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_scheduled_coefficient_rules_TariffVariableId",
            schema: "utility",
            table: "scheduled_coefficient_rules",
            column: "TariffVariableId");

        migrationBuilder.CreateIndex(
            name: "IX_scheduled_coefficient_rules_TariffVariableId_Priority",
            schema: "utility",
            table: "scheduled_coefficient_rules",
            columns: new[] { "TariffVariableId", "Priority" });

        migrationBuilder.CreateIndex(
            name: "IX_tariff_components_TariffPlanId",
            schema: "utility",
            table: "tariff_components",
            column: "TariffPlanId");

        migrationBuilder.CreateIndex(
            name: "IX_tariff_formulas_TariffPlanId",
            schema: "utility",
            table: "tariff_formulas",
            column: "TariffPlanId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_tariff_plans_UtilityType",
            schema: "utility",
            table: "tariff_plans",
            column: "UtilityType");

        migrationBuilder.CreateIndex(
            name: "IX_tariff_variables_TariffPlanId",
            schema: "utility",
            table: "tariff_variables",
            column: "TariffPlanId");

        migrationBuilder.CreateIndex(
            name: "IX_trusted_signing_keys_PublicKeyEd25519",
            schema: "integration",
            table: "trusted_signing_keys",
            column: "PublicKeyEd25519",
            unique: true,
            filter: "\"RevokedAtUtc\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_trusted_signing_keys_RevokedAtUtc",
            schema: "integration",
            table: "trusted_signing_keys",
            column: "RevokedAtUtc");

        migrationBuilder.CreateIndex(
            name: "ix_user_backup_codes_user_id",
            schema: "auth",
            table: "user_backup_codes",
            column: "UserId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_user_dashboards_UserId",
            schema: "dashboard",
            table: "user_dashboards",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_user_locations_UserId_DeviceKind_ReporterLabel_RecordedAtUtc",
            schema: "core",
            table: "user_locations",
            columns: new[] { "UserId", "DeviceKind", "ReporterLabel", "RecordedAtUtc" },
            descending: new[] { false, false, false, true });

        migrationBuilder.CreateIndex(
            name: "IX_user_locations_UserId_RecordedAtUtc",
            schema: "core",
            table: "user_locations",
            columns: new[] { "UserId", "RecordedAtUtc" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_user_pinned_dashboards_SharedDashboardId",
            schema: "dashboard",
            table: "user_pinned_dashboards",
            column: "SharedDashboardId");

        migrationBuilder.CreateIndex(
            name: "IX_user_presence_devices_UserId",
            schema: "core",
            table: "user_presence_devices",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_user_presence_devices_UserId_DeviceKind_ReporterLabel",
            schema: "core",
            table: "user_presence_devices",
            columns: new[] { "UserId", "DeviceKind", "ReporterLabel" },
            unique: true)
            .Annotation("Npgsql:NullsDistinct", false);

        migrationBuilder.CreateIndex(
            name: "IX_user_push_devices_UserId_Token",
            schema: "auth",
            table: "user_push_devices",
            columns: new[] { "UserId", "Token" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_user_roles_RoleId",
            schema: "auth",
            table: "user_roles",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "ix_user_totp_enrollments_user_id",
            schema: "auth",
            table: "user_totp_enrollments",
            column: "UserId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_user_webauthn_credentials_credential_id",
            schema: "auth",
            table: "user_webauthn_credentials",
            column: "CredentialId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_user_webauthn_credentials_user_id_revoked_at_utc",
            schema: "auth",
            table: "user_webauthn_credentials",
            columns: new[] { "UserId", "RevokedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_users_NormalizedUserName",
            schema: "auth",
            table: "users",
            column: "NormalizedUserName",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_utility_meters_LocationId",
            schema: "utility",
            table: "utility_meters",
            column: "LocationId");

        migrationBuilder.CreateIndex(
            name: "IX_utility_meters_ParentMeterId",
            schema: "utility",
            table: "utility_meters",
            column: "ParentMeterId");

        migrationBuilder.CreateIndex(
            name: "IX_utility_meters_SourceDeviceId",
            schema: "utility",
            table: "utility_meters",
            column: "SourceDeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_utility_meters_UtilityType",
            schema: "utility",
            table: "utility_meters",
            column: "UtilityType");

        migrationBuilder.CreateIndex(
            name: "IX_webhook_invocations_WebhookId_Timestamp",
            schema: "automations",
            table: "webhook_invocations",
            columns: new[] { "WebhookId", "Timestamp" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_widget_cache_entries_RepositoryId_WidgetId",
            schema: "widgets",
            table: "widget_cache_entries",
            columns: new[] { "RepositoryId", "WidgetId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_widget_installations_InstalledByUserId",
            schema: "widgets",
            table: "widget_installations",
            column: "InstalledByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_widget_installations_RepositoryId_WidgetId",
            schema: "widgets",
            table: "widget_installations",
            columns: new[] { "RepositoryId", "WidgetId" });

        migrationBuilder.CreateIndex(
            name: "IX_widget_repositories_CredentialId",
            schema: "widgets",
            table: "widget_repositories",
            column: "CredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_widget_repositories_Enabled",
            schema: "widgets",
            table: "widget_repositories",
            column: "Enabled");

        migrationBuilder.CreateIndex(
            name: "IX_widget_repositories_OwnerIndexId",
            schema: "widgets",
            table: "widget_repositories",
            column: "OwnerIndexId");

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

        migrationBuilder.CreateIndex(
            name: "ix_workload_tokens_instance_id",
            schema: "integration",
            table: "workload_tokens",
            column: "InstanceId");

        migrationBuilder.CreateIndex(
            name: "ix_workload_tokens_token_hash",
            schema: "integration",
            table: "workload_tokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateHypertable(
            tableName: "device_event_logs",
            timeColumnName: "OccurredAtUtc",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateHypertable(
            tableName: "device_state_events",
            timeColumnName: "OccurredAtUtc",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateHypertable(
            tableName: "integration_events",
            timeColumnName: "OccurredAtUtc",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateHypertable(
            tableName: "media_plane_viewer_negotiations",
            timeColumnName: "started_at",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateHypertable(
            tableName: "device_telemetry",
            timeColumnName: "RecordedAtUtc",
            schema: "telemetry",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateHypertable(
            tableName: "user_locations",
            timeColumnName: "RecordedAtUtc",
            schema: "core",
            chunkTimeInterval: "7 days");

        migrationBuilder.CreateHypertable(
            tableName: "webhook_invocations",
            timeColumnName: "Timestamp",
            schema: "automations",
            chunkTimeInterval: "7 days",
            migrateData: true);

        migrationBuilder.CreateContinuousAggregate(
            materializedViewName: "device_telemetry_hourly",
            parentName: "device_telemetry",
            schema: "telemetry",
            withNoData: true,
            createGroupIndexes: true,
            materializedOnly: true,
            timeBucketWidth: "1 hour",
            timeBucketSourceColumn: "RecordedAtUtc",
            aggregateFunctions: [
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Unit", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Max, "Unit"),
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Min", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Min, "NumericValue"),
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Avg", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Avg, "NumericValue"),
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Max", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Max, "NumericValue"),
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Sum", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Sum, "NumericValue"),
                new CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.ContinuousAggregateFunction("Count", CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions.EAggregateFunction.Count, "NumericValue")
            ],
            groupByColumns: ["logical_device_id", "MetricName"],
            whereClause: "\"NumericValue\" IS NOT NULL");

        migrationBuilder.AddContinuousAggregatePolicy(
            materializedViewName: "device_telemetry_hourly",
            schema: "telemetry",
            startOffset: "7 days",
            endOffset: "1 hour",
            scheduleInterval: "30 minutes");

        migrationBuilder.AddRetentionPolicy(
            tableName: "device_event_logs",
            schema: "telemetry",
            dropAfter: "90 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.AddRetentionPolicy(
            tableName: "device_state_events",
            schema: "telemetry",
            dropAfter: "90 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.AddRetentionPolicy(
            tableName: "media_plane_viewer_negotiations",
            schema: "telemetry",
            dropAfter: "62 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.AddRetentionPolicy(
            tableName: "device_telemetry",
            schema: "telemetry",
            dropAfter: "90 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.AddRetentionPolicy(
            tableName: "user_locations",
            schema: "core",
            dropAfter: "30 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.Sql("""
            INSERT INTO auth.role_permissions ("RoleId", "PermissionId") SELECT role."Id", permission."Id" FROM auth.roles AS role CROSS JOIN auth.permissions AS permission WHERE role."Id" = '0c8ca74a-5230-47d4-9e4a-71f396f3fe40' AND permission."Code" = 'dashboards.view' ON CONFLICT DO NOTHING;
            """);

        migrationBuilder.AddRetentionPolicy(
            tableName: "device_telemetry_hourly",
            schema: "telemetry",
            dropAfter: "1825 days",
            scheduleInterval: "1 day",
            maxRuntime: "00:00:00",
            maxRetries: -1,
            retryPeriod: "1 day");

        migrationBuilder.AddForeignKey(
            name: "FK_automations_workflows_WorkflowId",
            schema: "automation",
            table: "automations",
            column: "WorkflowId",
            principalSchema: "automation",
            principalTable: "workflows",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_blueprint_installations_workflows_WorkflowId",
            schema: "blueprints",
            table: "blueprint_installations",
            column: "WorkflowId",
            principalSchema: "automation",
            principalTable: "workflows",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.Sql(
            "CREATE INDEX IF NOT EXISTS ix_workflow_execution_logs_open "
            + "ON automation.workflow_execution_logs (started_at_utc) WHERE status = 0;");

        migrationBuilder.Sql(
            "CREATE INDEX IF NOT EXISTS ix_workflow_executions_state_journal_entry "
            + "ON automation.workflow_executions_state ((variables_json ->> 'JournalExecutionId')) "
            + "WHERE variables_json ->> 'JournalExecutionId' IS NOT NULL;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "DROP INDEX IF EXISTS automation.ix_workflow_executions_state_journal_entry;");

        migrationBuilder.Sql(
            "DROP INDEX IF EXISTS automation.ix_workflow_execution_logs_open;");

        migrationBuilder.DropForeignKey(
            name: "FK_blueprint_installations_workflows_WorkflowId",
            schema: "blueprints",
            table: "blueprint_installations");

        migrationBuilder.DropForeignKey(
            name: "FK_automations_workflows_WorkflowId",
            schema: "automation",
            table: "automations");

        migrationBuilder.DropRetentionPolicy(
            tableName: "device_telemetry_hourly",
            schema: "telemetry");

        migrationBuilder.DropRetentionPolicy(
            tableName: "device_event_logs",
            schema: "telemetry");

        migrationBuilder.DropRetentionPolicy(
            tableName: "device_state_events",
            schema: "telemetry");

        migrationBuilder.DropRetentionPolicy(
            tableName: "media_plane_viewer_negotiations",
            schema: "telemetry");

        migrationBuilder.DropRetentionPolicy(
            tableName: "device_telemetry",
            schema: "telemetry");

        migrationBuilder.DropRetentionPolicy(
            tableName: "user_locations",
            schema: "core");

        migrationBuilder.RemoveContinuousAggregatePolicy(
            materializedViewName: "device_telemetry_hourly",
            schema: "telemetry",
            ifExists: true);

        migrationBuilder.DropContinuousAggregate(
            materializedViewName: "device_telemetry_hourly",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "alert_delivery_outbox",
            schema: "core");

        migrationBuilder.DropTable(
            name: "alert_suppressions",
            schema: "core");

        migrationBuilder.DropTable(
            name: "alert_user_dismissals",
            schema: "core");

        migrationBuilder.DropTable(
            name: "alert_user_state",
            schema: "core");

        migrationBuilder.DropTable(
            name: "applied_snapshot_heads",
            schema: "core");

        migrationBuilder.DropTable(
            name: "applied_snapshot_versions",
            schema: "core");

        migrationBuilder.DropTable(
            name: "audit_entries",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "automation_triggers",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "baby_monitor_profile_members",
            schema: "core");

        migrationBuilder.DropTable(
            name: "blocked_egress_event",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "blueprint_cache_entries",
            schema: "blueprints");

        migrationBuilder.DropTable(
            name: "blueprint_installations",
            schema: "blueprints");

        migrationBuilder.DropTable(
            name: "blueprint_installs",
            schema: "blueprints");

        migrationBuilder.DropTable(
            name: "blueprint_repository_release_staging",
            schema: "blueprints");

        migrationBuilder.DropTable(
            name: "boot_state",
            schema: "bootstrap");

        migrationBuilder.DropTable(
            name: "data_protection_keys",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "device_access_overrides",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "device_access_time_windows",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "device_area_labels",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_capabilities",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_channel_labels",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_cloud_exposure",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "device_command_logs",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_current_states",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_event_logs",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "device_model_events",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_model_findings",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_model_jobs",
            schema: "core");

        migrationBuilder.DropTable(
            name: "device_state_events",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "device_telemetry",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "discovered_candidates",
            schema: "discovery");

        migrationBuilder.DropTable(
            name: "egress_allowlist_entry",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "external_identity_links",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "geofences",
            schema: "core");

        migrationBuilder.DropTable(
            name: "helper_expression_dependencies",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "integration_events",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "integration_settings",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "integration_statuses",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "local_credentials",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "media_plane_viewer_negotiations",
            schema: "telemetry");

        migrationBuilder.DropTable(
            name: "merge_suggestions",
            schema: "core");

        migrationBuilder.DropTable(
            name: "node_hardware_inventory",
            schema: "discovery");

        migrationBuilder.DropTable(
            name: "oauth_client_tokens",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "object_storage",
            schema: "core");

        migrationBuilder.DropTable(
            name: "object_storage_migration_objects",
            schema: "core");

        migrationBuilder.DropTable(
            name: "object_storage_providers",
            schema: "core");

        migrationBuilder.DropTable(
            name: "onboarding_sessions",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "personal_access_tokens",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "plugin_auto_update_subscriptions",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_grants",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_install_counts",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_installations",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_repository_releases",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "plugin_roll_turns",
            schema: "cluster");

        migrationBuilder.DropTable(
            name: "plugin_uninstall_tombstones",
            schema: "core");

        migrationBuilder.DropTable(
            name: "refresh_tokens",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "repository_credentials",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "resource_index_entries",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "role_permissions",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "runtime_settings",
            schema: "core");

        migrationBuilder.DropTable(
            name: "scene_access_overrides",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "scene_access_time_windows",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "scene_bridge_exposure",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "scene_device_actions",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "scheduled_coefficient_rules",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "tariff_components",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "tariff_formulas",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "trusted_signing_keys",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "user_backup_codes",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_dashboards",
            schema: "dashboard");

        migrationBuilder.DropTable(
            name: "user_geofence_signals",
            schema: "core");

        migrationBuilder.DropTable(
            name: "user_locations",
            schema: "core");

        migrationBuilder.DropTable(
            name: "user_pinned_dashboards",
            schema: "dashboard");

        migrationBuilder.DropTable(
            name: "user_preferences",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_presence_devices",
            schema: "core");

        migrationBuilder.DropTable(
            name: "user_push_devices",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_roles",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_totp_enrollments",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "user_webauthn_credentials",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "utility_meters",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "webhook_invocations",
            schema: "automations");

        migrationBuilder.DropTable(
            name: "widget_cache_entries",
            schema: "widgets");

        migrationBuilder.DropTable(
            name: "widget_installations",
            schema: "widgets");

        migrationBuilder.DropTable(
            name: "workflow_enabled_states",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workload_commands",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "workload_session_diagnostics",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "workload_settings",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "workload_tokens",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "alerts",
            schema: "core");

        migrationBuilder.DropTable(
            name: "automations",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "baby_monitor_profiles",
            schema: "core");

        migrationBuilder.DropTable(
            name: "blueprint_repositories",
            schema: "blueprints");

        migrationBuilder.DropTable(
            name: "device_sources",
            schema: "core");

        migrationBuilder.DropTable(
            name: "helpers",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "object_storage_migration",
            schema: "core");

        migrationBuilder.DropTable(
            name: "plugin_repositories",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "resource_indexes",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "permissions",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "scenes",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "tariff_variables",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "shared_dashboards",
            schema: "dashboard");

        migrationBuilder.DropTable(
            name: "roles",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "widget_repositories",
            schema: "widgets");

        migrationBuilder.DropTable(
            name: "plugin_instances",
            schema: "integration");

        migrationBuilder.DropTable(
            name: "automation_folders",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "logical_devices",
            schema: "core");

        migrationBuilder.DropTable(
            name: "tariff_plans",
            schema: "utility");

        migrationBuilder.DropTable(
            name: "users",
            schema: "auth");

        migrationBuilder.DropTable(
            name: "rooms",
            schema: "core");

        migrationBuilder.DropTable(
            name: "homes",
            schema: "core");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:pgcrypto", ",,")
            .OldAnnotation("Npgsql:PostgresExtension:timescaledb", ",,");
    }
}
