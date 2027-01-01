using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Watching;

public sealed class ConfigTablesTests
{
    private const long MemoryLimitBytes = 5_000_000;

    private static readonly ConfigTables[] Tables = [.. BuildModels().Select(ConfigTables.For)];

    public static TheoryData<string, ConfigGroup[]> Statements => new()
    {
        { "UPDATE core.logical_devices AS l\nSET \"FriendlyName\" = @p\nWHERE l.\"Id\" = @id", [ConfigGroup.Devices] },
        { "UPDATE core.logical_devices AS l\nSET \"UpdatedAtUtc\" = @p\nWHERE l.\"FriendlyName\" = @name", [] },
        { "UPDATE core.device_sources AS d SET \"Health\" = @h, \"LastSeenAtUtc\" = @t WHERE d.\"ExternalId\" = @e", [] },
        { "UPDATE integration.plugin_instances AS p\nSET \"IsEnabled\" = FALSE\nWHERE p.\"Id\" = @id", [ConfigGroup.Plugins] },
        { "DELETE FROM auth.device_access_time_windows AS d\nWHERE d.\"UserId\" = @user", [ConfigGroup.Access] },
        { "insert into integration.scene_bridge_exposure (scene_id, is_exposed) values (@a, @b) on conflict (scene_id) do update set is_exposed = excluded.is_exposed", [ConfigGroup.Matter] },
        { "INSERT INTO integration.device_cloud_exposure AS d (logical_device_id, metadata_json) SELECT {0}, c.doc FROM carried AS c", [ConfigGroup.Matter] },
        { "INSERT INTO core.device_current_states (device_source_id, typed_state_json) VALUES (@a, @b) ON CONFLICT (device_source_id) DO UPDATE SET typed_state_json = EXCLUDED.typed_state_json", [] },
        { "UPDATE core.device_current_states AS d SET capability_descriptor_json = @p WHERE d.device_source_id = @id", [ConfigGroup.Matter] },
        { "UPDATE core.device_sources AS d SET \"LogicalDeviceId\" = @p WHERE d.\"Id\" = @id", [ConfigGroup.Devices, ConfigGroup.Matter] },
        { "WITH removed AS (DELETE FROM integration.device_cloud_exposure AS t WHERE t.logical_device_id = {0} RETURNING 1) SELECT count(*) FROM removed", [ConfigGroup.Matter] },
        { "UPDATE integration.integration_settings AS i SET \"ValueJson\" = @v", [ConfigGroup.Matter, ConfigGroup.SignIn, ConfigGroup.MediaPlane] },
        { "UPDATE auth.users_archive SET \"Status\" = 1", [] },
        { "SELECT l.\"FriendlyName\" FROM core.logical_devices AS l FOR UPDATE", [] },
        { "UPDATE core.logical_devices SET \"UpdatedAtUtc\" = now() WHERE \"Id\" = @a; UPDATE automation.automations SET \"IsEnabled\" = TRUE WHERE \"Id\" = @b", [ConfigGroup.Automations, ConfigGroup.References] },
        { "UPDATE automation.automations AS a SET \"TriggerMatchMode\" = @mode WHERE a.\"Id\" = @id", [ConfigGroup.Automations] },
        { "update CORE.Logical_Devices set friendlyname = @p where id = @id", [ConfigGroup.Devices] },
        { "UPDATE \"core\".\"logical_devices\" SET \"FriendlyName\" = @p WHERE \"Id\" = @id", [ConfigGroup.Devices] },
        { "UPDATE ONLY core.logical_devices AS l SET \"DeviceType\" = @p", [ConfigGroup.Devices] },
        { "UPDATE ONLY core.logical_devices AS l SET \"UpdatedAtUtc\" = @p", [] },
        { "DELETE FROM ONLY \"auth\".\"user_roles\" WHERE \"UserId\" = @user", [ConfigGroup.Access] },
        { "INSERT INTO \"core\".\"logical_devices\" AS \"l\" (\"Id\", \"FriendlyName\") VALUES (@id, @name)", [ConfigGroup.Devices] },
        { "INSERT INTO core.logical_devices AS l (\"Id\", \"UpdatedAtUtc\") SELECT s.\"Id\", s.\"FriendlyName\" FROM staged AS s", [] },
        { "INSERT INTO core.logical_devices SELECT * FROM staged", [ConfigGroup.Devices, ConfigGroup.Matter, ConfigGroup.BabyMonitor] },
        { "UPDATE core.logical_devices AS l SET \"RoomId\" = @p WHERE l.\"Id\" = @id", [ConfigGroup.Devices, ConfigGroup.Matter] },
        { "UPDATE core.logical_devices AS l SET basic_tile_preferences = @p WHERE l.\"Id\" = @id", [ConfigGroup.Devices] },
        { "UPDATE core.logical_devices AS l SET exclude_from_average_temperature = l.exclude_from_average_temperature OR @p", [ConfigGroup.Devices] },
        { "UPDATE core.logical_devices AS l SET replaced_by_device_id = @p WHERE l.\"Id\" = @id", [ConfigGroup.Devices] },
        { "UPDATE core.user_presence_devices AS u SET \"DeviceKind\" = @p", [ConfigGroup.Access] },
        { "UPDATE core.user_presence_devices AS u SET \"ReporterLabel\" = @p", [ConfigGroup.Access] },
        { "UPDATE core.rooms AS r SET \"Name\" = @p WHERE r.\"Id\" = @id", [ConfigGroup.Devices, ConfigGroup.Matter] },
        { "UPDATE core.rooms AS r SET \"SortOrder\" = @p WHERE r.\"Id\" = @id", [] },
        { "INSERT INTO auth.roles (\"Id\", \"Description\") VALUES (@id, @text)", [ConfigGroup.Access] },
        { "UPDATE auth.roles SET \"Name\" = @name", [] },
        { "UPDATE core.logical_devices SET \"FriendlyName\" = @a; DELETE FROM auth.user_roles; INSERT INTO automation.helpers (\"Name\") VALUES (@b)", [ConfigGroup.Devices, ConfigGroup.Access, ConfigGroup.Helpers] },
        { "UPDATE core.logical_devices SET \"FriendlyNameNormalized\" = @a, \"OldFriendlyName\" = @b, \"Device_DeviceType\" = @c", [] },
        { "INSERT INTO automation.scenes (\"DisplayName\", \"IsEnabledByDefault\") VALUES (@a, @b)", [] },
        { "DELETE FROM archive_core.logical_devices; DELETE FROM core.logical_devices_archive", [] },
        { "DELETE FROM integration.plugin_pool_assignments_old; DELETE FROM integration.plugin_pool", [] },
        { "UPDATE automation.helpers SET \"ExpressionBody\" = @body", [ConfigGroup.Helpers] },
        { "UPDATE automation.helpers SET \"EvaluationDebounceMs\" = @wait", [ConfigGroup.Helpers] },
        { "UPDATE automation.helpers SET \"Type\" = @type", [ConfigGroup.Helpers] },
        { "UPDATE automation.helpers SET \"ResultType\" = @result", [ConfigGroup.Helpers] },
        { "UPDATE automation.helpers SET \"ConfigJson\" = @config", [ConfigGroup.Helpers] },
        { "UPDATE core.alert_delivery_outbox AS o SET state = @state WHERE o.id = @id", [ConfigGroup.Deliveries] },
        { "DELETE FROM core.user_notifications AS u WHERE u.created_at_utc < @at", [ConfigGroup.Deliveries] },
        { "UPDATE core.alerts SET last_seen_at_utc = @at", [] },
        { "UPDATE core.alerts SET message = @message", [ConfigGroup.Alerts] },
        { "UPDATE integration.plugin_pools SET is_default = @default", [] },
        { "UPDATE integration.plugin_pools SET token_hash = @hash", [ConfigGroup.Plugins] },
        { "UPDATE integration.plugin_pools SET required_processes = @count", [ConfigGroup.Deployments] },
        { "UPDATE integration.plugin_operations AS o SET finished_utc = @at WHERE o.id = @id", [ConfigGroup.Upkeep] },
        { "UPDATE integration.plugin_grants AS g SET update_restore_point_json = NULL WHERE g.\"Id\" = @id", [ConfigGroup.Upkeep] },
        { "UPDATE workloads.workload_update_intents AS i SET completed_at_utc = @at WHERE i.id = @id", [ConfigGroup.Upkeep] },
        { "UPDATE integration.onboarding_sessions AS s SET \"Status\" = @status WHERE s.\"Id\" = @id", [ConfigGroup.Upkeep] },
        { "UPDATE integration.trusted_signing_keys SET \"PublicKeyMlDsa65\" = @key", [ConfigGroup.Upkeep] },
        { "UPDATE integration.trusted_signing_keys SET \"SignedByIdentifier\" = @signer", [ConfigGroup.Upkeep] },
        { "UPDATE integration.trusted_signing_keys SET \"Note\" = @note", [ConfigGroup.Upkeep] },
        { "UPDATE integration.trusted_signing_keys SET \"TrustedAtUtc\" = @at", [ConfigGroup.Upkeep] },
        { "UPDATE integration.trusted_signing_keys SET \"RevokedAtUtc\" = @at", [ConfigGroup.Upkeep] },
        { "UPDATE automation.workflows AS w SET current_version_id = @version WHERE w.id = @id", [ConfigGroup.Workflows, ConfigGroup.References] },
        { "UPDATE automation.workflows SET execution_timeout_seconds = @timeout", [ConfigGroup.Workflows, ConfigGroup.References] },
        { "UPDATE automation.workflows SET retry_policy_json = @policy", [ConfigGroup.Workflows, ConfigGroup.References] },
        { "UPDATE automation.workflows SET name = @name, revision = revision + 1", [ConfigGroup.Workflows, ConfigGroup.References] },
        { "UPDATE automation.workflows SET revision = revision + 1", [] },
        { "UPDATE automation.scenes SET \"Name\" = @name", [ConfigGroup.Matter, ConfigGroup.References] },
        { "UPDATE automation.scenes SET \"IsEnabled\" = @enabled", [ConfigGroup.Matter] },
        { "UPDATE automation.scene_device_actions SET logical_device_id = @device", [ConfigGroup.References] },
        { "DELETE FROM automation.scene_device_actions WHERE \"SceneId\" = @scene", [ConfigGroup.References] },
        { "UPDATE dashboard.shared_dashboards SET \"DefinitionJson\" = @json, \"UpdatedAtUtc\" = @at", [ConfigGroup.References] },
        { "UPDATE dashboard.shared_dashboards SET \"Name\" = @name", [ConfigGroup.References] },
        { "UPDATE dashboard.shared_dashboards SET \"IsDefault\" = @default", [] },
        { "INSERT INTO automation.automation_holds (automation_id, reason, placed_at) VALUES (@a, @b, @c) ON CONFLICT (automation_id, reason) DO UPDATE SET detail = EXCLUDED.detail", [ConfigGroup.Automations, ConfigGroup.References] },
        { "DELETE FROM automation.automation_holds AS h WHERE h.automation_id = @id", [ConfigGroup.Automations, ConfigGroup.References] },
        { "UPDATE automation.automation_holds SET detail = @detail", [] },
        { "UPDATE automation.automations SET \"Name\" = @name", [ConfigGroup.Automations, ConfigGroup.References] },
        { "UPDATE core.device_model_findings SET cleared_at = @at", [ConfigGroup.References] },
        { "UPDATE core.device_model_findings SET severity = @severity", [ConfigGroup.References] },
        { "UPDATE core.device_model_findings SET message = @message", [] },
        { "UPDATE core.geofences SET \"MinLatitude\" = @min, \"RadiusMeters\" = @radius", [ConfigGroup.Geofences] },
        { "UPDATE core.geofences SET \"Name\" = @name", [] },
        { "DELETE FROM core.geofences AS g WHERE g.\"UserId\" = @user", [ConfigGroup.Geofences] },
        { "UPDATE core.logical_devices SET retired_at_utc = @at", [ConfigGroup.Devices, ConfigGroup.BabyMonitor] },
        { "UPDATE auth.users SET \"DisplayName\" = @name", [ConfigGroup.Access, ConfigGroup.BabyMonitor] },
        { "UPDATE auth.users SET \"UserName\" = @name", [ConfigGroup.Access] },
        { "UPDATE auth.users SET \"Status\" = @status", [ConfigGroup.Access, ConfigGroup.BabyMonitor] },
        { "UPDATE core.baby_monitor_profiles SET \"CameraDeviceId\" = @camera", [ConfigGroup.BabyMonitor] },
        { "DELETE FROM core.baby_monitor_profile_members WHERE \"UserId\" = @user", [ConfigGroup.BabyMonitor] },
        { HelperValueWriter.WriteSql, [] },
        { HelperGrain.ClaimSql, [] },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void A_statement_belongs_to_the_groups_whose_columns_it_writes(string sql, ConfigGroup[] groups) =>
        Tables.SelectMany(tables => tables.GroupsWrittenBy(sql)).Distinct().Should().BeEquivalentTo(groups);

    [Fact]
    public void Building_the_tables_and_matching_every_statement_takes_little_memory()
    {
        var models = BuildModels();
        var statements = Statements.Select(row => row.Data.Item1).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        foreach (var tables in models.Select(ConfigTables.For))
        {
            foreach (var sql in statements)
                tables.GroupsWrittenBy(sql);
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(MemoryLimitBytes);
    }

    private static IModel[] BuildModels()
    {
        using var db = new ReeveDbContext(Options<ReeveDbContext>().Options);
        using var workloads = new WorkloadsDbContext(Options<WorkloadsDbContext>().Options, new WorkloadsStoreOptions());
        using var workflows = new WorkflowDbContext(Options<WorkflowDbContext>().UseWorkflowPostgreSqlSchema().Options);
        return [db.Model, workloads.Model, workflows.Model];
    }

    private static DbContextOptionsBuilder<TContext> Options<TContext>()
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>().UseNpgsql("Host=unused").EnableServiceProviderCaching(false);
}
