using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Watching;

public sealed class ConfigTablesTests
{
    private static readonly ConfigTables Tables = Load();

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
        { "UPDATE core.logical_devices SET \"UpdatedAtUtc\" = now() WHERE \"Id\" = @a; UPDATE automation.automations SET \"IsEnabled\" = TRUE WHERE \"Id\" = @b", [ConfigGroup.Automations] },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void A_statement_belongs_to_the_groups_whose_columns_it_writes(string sql, ConfigGroup[] groups) =>
        Tables.GroupsWrittenBy(sql).Should().BeEquivalentTo(groups);

    private static ConfigTables Load()
    {
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options);
        return ConfigTables.For(db.Model);
    }
}
