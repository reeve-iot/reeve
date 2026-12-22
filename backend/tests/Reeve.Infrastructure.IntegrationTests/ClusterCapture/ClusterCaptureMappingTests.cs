using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ClusterCaptureMappingTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Later = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record AddCase(Func<ClusterCaptureWorld, ReeveDbContext, Task> Arrange, string Type, Func<ClusterCaptureWorld, string?> Key);

    private sealed record ChangeCase(
        Func<ClusterCaptureWorld, ReeveDbContext, Task<object>> Load,
        string Column,
        string? Type,
        Func<ClusterCaptureWorld, string?> Key);

    private static AddCase Adds(Func<ClusterCaptureWorld, object> make, string type, Func<ClusterCaptureWorld, string?> key) =>
        new((w, db) =>
        {
            db.Add(make(w));
            return Task.CompletedTask;
        }, type, key);

    private static readonly Dictionary<string, AddCase> Additions = new()
    {
        ["Role"] = Adds(_ => new Role(Guid.NewGuid(), $"Added {Guid.NewGuid():N}", "Added", false), "access", _ => null),
        ["RolePermission"] = Adds(w => new RolePermission(w.RoleId, w.PermissionId), "access", _ => null),
        ["UserRole"] = Adds(w => new UserRole(w.UserId, w.SecondRoleId, Later), "access", w => w.UserId.ToString()),
        ["User"] = Adds(
            _ => new User(AddedUserId, $"user_{AddedUserId:N}", "Added", null, UserStatus.Active, false), "access", _ => AddedUserId.ToString()),
        ["PersonalAccessToken"] = Adds(
            w => PersonalAccessToken.Create(Guid.NewGuid(), w.UserId, "added", new string('b', 64), "bcdefghi", Later, null),
            "access", w => w.UserId.ToString()),
        ["DeviceAccessOverride"] = Adds(
            w => new DeviceAccessOverride(w.UserId, w.DeviceId, DeviceAccessOverrideMode.Hidden, Later), "access", w => w.UserId.ToString()),
        ["UserPresenceDevice"] = Adds(
            w => new UserPresenceDevice(w.DeviceId, w.UserId, Reeve.Contracts.DeviceKind.Phone, null), "access", w => w.UserId.ToString()),
        ["SceneAccessOverride"] = Adds(
            w => new SceneAccessOverride(w.UserId, w.SceneId, SceneAccessOverrideMode.Hidden, Later), "access", w => w.UserId.ToString()),
        ["DeviceAccessTimeWindow"] = Adds(
            w => new DeviceAccessTimeWindow(Guid.NewGuid(), w.UserId, w.DeviceId, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(17, 0)),
            "access", w => w.UserId.ToString()),
        ["SceneAccessTimeWindow"] = Adds(
            w => new SceneAccessTimeWindow(Guid.NewGuid(), w.UserId, w.SceneId, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(17, 0)),
            "access", w => w.UserId.ToString()),
        ["PluginInstallation"] = Adds(
            w => new PluginInstallation(Guid.NewGuid(), "added-installation-type", "1.0.0", w.UserId, Later),
            "plugin_type", _ => "added-installation-type"),
        ["PluginUninstallTombstone"] = Adds(
            _ => new PluginUninstallTombstone("added-tombstone-type"), "plugin_type", _ => "added-tombstone-type"),
        ["PluginInstance"] = Adds(
            _ => new PluginInstance(AddedInstanceId, "added-plugin", "Added", true, Later), "plugin_instance", _ => AddedInstanceId.ToString()),
        ["PluginGrant"] = Adds(
            _ => new PluginGrant(Guid.NewGuid(), "added-grant-type", ["a"], [], [], Later), "plugin_grant", _ => "added-grant-type"),
        ["PluginPoolAssignment"] = new(
            (_, db) =>
            {
                db.Add(new PluginPoolAssignment("added-assigned-type", "capture-poolx", Later));
                return Task.CompletedTask;
            },
            "plugin_pool_assignment", _ => "added-assigned-type"),
        ["LogicalDevice"] = Adds(
            w => new LogicalDevice(
                AddedDeviceId, "Light", "Added lamp", null, new DeviceSource(w.PluginInstanceId, "added-device-source", "Light", null, Later), Later),
            "device", _ => AddedDeviceId.ToString()),
        ["DeviceSource"] = new(
            async (w, db) =>
            {
                var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == w.DeviceId);
                var source = new DeviceSource(w.PluginInstanceId, "attached-source", "Light", null, Later);
                device.AttachSource(source, Later.AddDays(10));
                db.DeviceSources.Add(source);
            },
            "device", w => w.DeviceId.ToString()),
        ["Helper"] = Adds(
            w => new Helper(AddedHelperId, HelperType.Boolean, $"helper_{AddedHelperId:N}", "Added", "false", "{}", null, w.UserId, Later),
            "helper", _ => AddedHelperId.ToString()),
        ["HelperExpressionDependency"] = Adds(
            w => new HelperExpressionDependency(Guid.NewGuid(), w.HelperId, "helper:upstream", Later),
            "helper", w => w.HelperId.ToString()),
        ["Automation"] = Adds(
            w => new Automation(AddedAutomationId, "Added", null, w.SecondWorkflowId, null, true, false, w.UserId, Later),
            "automation", _ => AddedAutomationId.ToString()),
        ["AutomationTrigger"] = Adds(
            w => new AutomationTrigger(Guid.NewGuid(), w.AutomationId, "manual", "{}", true, Later), "automation", w => w.AutomationId.ToString()),
        ["WorkflowEnabledState"] = Adds(
            w => new WorkflowEnabledState(w.SecondWorkflowId, true), "workflow", w => w.SecondWorkflowId.ToString()),
        ["UtilityMeter"] = Adds(
            w => new UtilityMeter(
                AddedMeterId, "Added", UtilityType.Gas, w.DeviceId, "volume", "m3", MeasurementKind.CumulativeCounter, null, null, true, null, Later),
            "utility_meter", _ => AddedMeterId.ToString()),
        ["Scene"] = Adds(
            w => new Scene(AddedSceneId, "Added", null, null, null, true, w.UserId, Later), "matter_bridge", _ => AddedSceneId.ToString()),
        ["DeviceAreaLabel"] = Adds(
            w => new DeviceAreaLabel(w.DeviceId, "added-area", "Added"), "matter_bridge", w => w.DeviceId.ToString()),
        ["EgressAllowlistEntry"] = Adds(
            _ => new EgressAllowlistEntry(
                Guid.NewGuid(), EgressAllowlistEntryKind.Host, "added.example.org", true, null, null, Later, Later),
            "egress", _ => null),
        ["ObjectStorageProviderEntity"] = Adds(
            _ => new Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderEntity
            {
                Name = "added-provider",
                Kind = Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderKind.Filesystem,
                Settings = "{}",
                CreatedUtc = Later,
                UpdatedUtc = Later,
            },
            "object-storage", _ => null),
        ["ResourceIndex"] = Adds(
            w => new ResourceIndex(Guid.NewGuid(), "Added index", "https://added.example.org/index.json", "main", 0, null, w.UserId, Later),
            "indexes", _ => null),
    };

    private static readonly Guid AddedUserId = Guid.NewGuid();
    private static readonly Guid AddedInstanceId = Guid.NewGuid();
    private static readonly Guid AddedDeviceId = Guid.NewGuid();
    private static readonly Guid AddedHelperId = Guid.NewGuid();
    private static readonly Guid AddedAutomationId = Guid.NewGuid();
    private static readonly Guid AddedMeterId = Guid.NewGuid();
    private static readonly Guid AddedSceneId = Guid.NewGuid();

    private static Func<ClusterCaptureWorld, ReeveDbContext, Task<object>> Load<T>(
        Func<ClusterCaptureWorld, ReeveDbContext, Task<T>> load)
        where T : class =>
        async (w, db) => await load(w, db);

    private static readonly Dictionary<string, ChangeCase> Changes = new()
    {
        ["LogicalDevice.FailoverPolicy"] = new(
            Load((w, db) => db.LogicalDevices.SingleAsync(d => d.Id == w.DeviceId)), "FailoverPolicy", "device", w => w.DeviceId.ToString()),
        ["LogicalDevice.FreshnessTtlSecondsOverride"] = new(
            Load((w, db) => db.LogicalDevices.SingleAsync(d => d.Id == w.DeviceId)), "FreshnessTtlSecondsOverride", "device", w => w.DeviceId.ToString()),
        ["DeviceSource.Priority"] = new(
            Load((w, db) => db.DeviceSources.SingleAsync(s => s.Id == w.SourceId)), "Priority", "device", w => w.DeviceId.ToString()),
        ["DeviceSource.FriendlyName"] = new(
            Load((w, db) => db.DeviceSources.SingleAsync(s => s.Id == w.SourceId)), "FriendlyName", "device", w => w.DeviceId.ToString()),
        ["Helper.DisplayName"] = new(
            Load((w, db) => db.Helpers.SingleAsync(h => h.Id == w.HelperId)), "DisplayName", "helper", w => w.HelperId.ToString()),
        ["Helper.ConfigJson"] = new(
            Load((w, db) => db.Helpers.SingleAsync(h => h.Id == w.HelperId)), "ConfigJson", "helper", w => w.HelperId.ToString()),
        ["Automation.IsEnabled"] = new(
            Load((w, db) => db.Automations.SingleAsync(a => a.Id == w.AutomationId)), "IsEnabled", "automation", w => w.AutomationId.ToString()),
        ["Automation.InputParametersJson"] = new(
            Load((w, db) => db.Automations.SingleAsync(a => a.Id == w.AutomationId)), "InputParametersJson", "automation", w => w.AutomationId.ToString()),
        ["AutomationTrigger.IsEnabled"] = new(
            Load((w, db) => db.AutomationTriggers.SingleAsync(t => t.Id == w.TriggerId)), "IsEnabled", "automation", w => w.AutomationId.ToString()),
        ["PluginInstance.IsEnabled"] = new(
            Load((w, db) => db.PluginInstances.SingleAsync(p => p.Id == w.PluginInstanceId)), "IsEnabled", "plugin_instance", w => w.PluginInstanceId.ToString()),
        ["PluginGrant.GrantedHostsCsv"] = new(
            Load((w, db) => db.PluginGrants.SingleAsync(g => g.PluginTypeId == w.GrantTypeId)), "GrantedHostsCsv", "plugin_grant", w => w.GrantTypeId),
        ["PluginPoolAssignment.PoolId"] = new(
            Load((w, db) => db.PluginPoolAssignments.SingleAsync(a => a.PluginTypeId == w.AssignmentTypeId)), "PoolId", "plugin_pool_assignment", w => w.AssignmentTypeId),
        ["PluginInstallation.InstalledVersion"] = new(
            Load((w, db) => db.PluginInstallations.SingleAsync(i => i.PluginTypeId == w.InstallationTypeId)), "InstalledVersion", "plugin_type", w => w.InstallationTypeId),
        ["PersonalAccessToken.RevokedAtUtc"] = new(
            Load((w, db) => db.PersonalAccessTokens.SingleAsync(t => t.Id == w.TokenId)), "RevokedAtUtc", "access", w => w.UserId.ToString()),
        ["PersonalAccessToken.ExpiresAtUtc"] = new(
            Load((w, db) => db.PersonalAccessTokens.SingleAsync(t => t.Id == w.TokenId)), "ExpiresAtUtc", "access", w => w.UserId.ToString()),
        ["User.Status"] = new(
            Load((w, db) => db.Users.SingleAsync(u => u.Id == w.SecondUserId)), "Status", "access", w => w.SecondUserId.ToString()),
        ["Home.TimeZoneId"] = new(
            Load((_, db) => db.Homes.FirstAsync()), "TimeZoneId", "access", _ => null),
        ["Scene.IsEnabled"] = new(
            Load((w, db) => db.Scenes.SingleAsync(s => s.Id == w.SceneId)), "IsEnabled", "matter_bridge", w => w.SceneId.ToString()),
        ["UtilityMeter.MeasurementKind"] = new(
            Load((w, db) => db.UtilityMeters.SingleAsync(m => m.Id == w.MeterId)), "MeasurementKind", "utility_meter", w => w.MeterId.ToString()),
        ["EgressAllowlistEntry.Enabled"] = new(
            Load((w, db) => db.EgressAllowlistEntries.SingleAsync(e => e.Id == w.EgressEntryId)), "Enabled", "egress", _ => null),
        ["ResourceIndex.Enabled"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "Enabled", "indexes", _ => null),
        ["ResourceIndex.Priority"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "Priority", "indexes", _ => null),

        ["ResourceIndex.ETag"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "ETag", null, _ => null),
        ["ResourceIndex.LastSyncedAtUtc"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "LastSyncedAtUtc", null, _ => null),
        ["ResourceIndex.LastSyncError"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "LastSyncError", null, _ => null),
        ["ResourceIndex.PublisherPublicKeyMlDsa65"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "PublisherPublicKeyMlDsa65", null, _ => null),
        ["ResourceIndex.LastGeneratedAtUtc"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "LastGeneratedAtUtc", null, _ => null),
        ["ResourceIndex.PublisherSignedByIdentifier"] = new(
            Load((w, db) => db.ResourceIndexes.SingleAsync(i => i.Id == w.IndexId)), "PublisherSignedByIdentifier", null, _ => null),

        ["LogicalDevice.LastActiveSourceId"] = new(
            Load((w, db) => db.LogicalDevices.SingleAsync(d => d.Id == w.DeviceId)), "LastActiveSourceId", null, _ => null),
        ["LogicalDevice.UpdatedAtUtc"] = new(
            Load((w, db) => db.LogicalDevices.SingleAsync(d => d.Id == w.DeviceId)), "UpdatedAtUtc", null, _ => null),
        ["DeviceSource.Health"] = new(
            Load((w, db) => db.DeviceSources.SingleAsync(s => s.Id == w.SourceId)), "Health", null, _ => null),
        ["DeviceSource.LastSeenAtUtc"] = new(
            Load((w, db) => db.DeviceSources.SingleAsync(s => s.Id == w.SourceId)), "LastSeenAtUtc", null, _ => null),
        ["DeviceSource.ReportedName"] = new(
            Load((w, db) => db.DeviceSources.SingleAsync(s => s.Id == w.SourceId)), "ReportedName", null, _ => null),
        ["Helper.ValueJson"] = new(
            Load((w, db) => db.Helpers.SingleAsync(h => h.Id == w.HelperId)), "ValueJson", null, _ => null),
        ["Helper.LastEvaluationStatus"] = new(
            Load((w, db) => db.Helpers.SingleAsync(h => h.Id == w.HelperId)), "LastEvaluationStatus", null, _ => null),
        ["Automation.ModelResumeEligible"] = new(
            Load((w, db) => db.Automations.SingleAsync(a => a.Id == w.AutomationId)), "ModelResumeEligible", null, _ => null),
        ["Automation.DisabledReason"] = new(
            Load((w, db) => db.Automations.SingleAsync(a => a.Id == w.AutomationId)), "DisabledReason", null, _ => null),
        ["PluginInstance.RequiresReauth"] = new(
            Load((w, db) => db.PluginInstances.SingleAsync(p => p.Id == w.PluginInstanceId)), "RequiresReauth", null, _ => null),
        ["PluginInstance.SignatureStatus"] = new(
            Load((w, db) => db.PluginInstances.SingleAsync(p => p.Id == w.PluginInstanceId)), "SignatureStatus", null, _ => null),
        ["PluginInstallation.SignatureStatus"] = new(
            Load((w, db) => db.PluginInstallations.SingleAsync(i => i.PluginTypeId == w.InstallationTypeId)), "SignatureStatus", "plugin_type", w => w.InstallationTypeId),
        ["PluginGrant.UpdatedAtUtc"] = new(
            Load((w, db) => db.PluginGrants.SingleAsync(g => g.PluginTypeId == w.GrantTypeId)), "UpdatedAtUtc", null, _ => null),
        ["PluginGrant.UpdateRestorePointJson"] = new(
            Load((w, db) => db.PluginGrants.SingleAsync(g => g.PluginTypeId == w.GrantTypeId)), "UpdateRestorePointJson", null, _ => null),
        ["PluginPoolAssignment.AssignedAtUtc"] = new(
            Load((w, db) => db.PluginPoolAssignments.SingleAsync(a => a.PluginTypeId == w.AssignmentTypeId)), "AssignedAtUtc", null, _ => null),
        ["PersonalAccessToken.LastUsedAtUtc"] = new(
            Load((w, db) => db.PersonalAccessTokens.SingleAsync(t => t.Id == w.TokenId)), "LastUsedAtUtc", null, _ => null),
        ["User.DisplayName"] = new(
            Load((w, db) => db.Users.SingleAsync(u => u.Id == w.SecondUserId)), "DisplayName", null, _ => null),
        ["Scene.LastActivatedAtUtc"] = new(
            Load((w, db) => db.Scenes.SingleAsync(s => s.Id == w.SceneId)), "LastActivatedAtUtc", null, _ => null),
    };

    public static IEnumerable<object[]> AddedEntities => Additions.Keys.Select(name => new object[] { name });

    public static IEnumerable<object[]> CountedChanges => Changes.Where(c => c.Value.Type is not null).Select(c => new object[] { c.Key });

    public static IEnumerable<object[]> UncountedChanges => Changes.Where(c => c.Value.Type is null).Select(c => new object[] { c.Key });

    [Theory]
    [MemberData(nameof(AddedEntities))]
    public async Task Saving_an_added_row_of_a_mapped_entity_captures_its_aggregate(string entity)
    {
        var added = Additions[entity];

        var entries = await world.CapturedAsync(async db =>
        {
            await added.Arrange(world, db);
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([(added.Type, added.Key(world))], $"a {entity} row was added");
    }

    [Theory]
    [MemberData(nameof(CountedChanges))]
    public async Task Changing_a_counted_column_captures_the_aggregate(string change)
    {
        var counted = Changes[change];

        var entries = await world.CapturedAsync(db => ChangeAsync(db, counted));

        entries.Should().Equal([(counted.Type!, counted.Key(world))], $"{change} is a counted column");
    }

    [Theory]
    [MemberData(nameof(UncountedChanges))]
    public async Task Changing_a_column_that_is_not_counted_captures_nothing(string change)
    {
        var uncounted = Changes[change];

        var entries = await world.CapturedAsync(db => ChangeAsync(db, uncounted));

        entries.Should().BeEmpty($"{change} is runtime or derived state, which no reconciler reads");
    }

    [Fact]
    public async Task Deleting_an_automation_captures_it_though_its_triggers_go_with_it_unloaded()
    {
        var deleted = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Automations.Add(new Automation(deleted, "Doomed", null, world.SecondWorkflowId, null, true, false, world.UserId, Later));
            await db.SaveChangesAsync();
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), deleted, "manual", "{}", true, Later));
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedAsync(async db =>
        {
            db.Automations.Remove(await db.Automations.SingleAsync(a => a.Id == deleted));
            await db.SaveChangesAsync();
        });

        entries.Should().BeEquivalentTo([("automation", deleted.ToString()), ("automation", (string?)null)],
            "the cascade deletes triggers the tracker never loaded, which reeve-cluster 3.3.0 logs as a keyless entry");
    }

    [Fact]
    public async Task Renaming_an_area_label_captures_the_device_for_the_matter_bridge()
    {
        var area = $"rename-{Guid.NewGuid():N}";
        await SeedAreaLabelAsync(area);

        var entries = await world.CapturedAsync(async db =>
        {
            (await db.DeviceAreaLabels.SingleAsync(l => l.LogicalDeviceId == world.DeviceId && l.AreaId == area)).SetLabel("Renamed");
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([("matter_bridge", world.DeviceId.ToString())], "the bridge shows the label, so a rename must wake its owner");
    }

    [Fact]
    public async Task Deleting_an_area_label_captures_the_device_for_the_matter_bridge()
    {
        var area = $"delete-{Guid.NewGuid():N}";
        await SeedAreaLabelAsync(area);

        var entries = await world.CapturedAsync(async db =>
        {
            db.DeviceAreaLabels.Remove(await db.DeviceAreaLabels.SingleAsync(l => l.LogicalDeviceId == world.DeviceId && l.AreaId == area));
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([("matter_bridge", world.DeviceId.ToString())], "clearing a label returns the area to its token at the bridge");
    }

    private async Task SeedAreaLabelAsync(string area)
    {
        await using var seed = world.Scope();
        var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAreaLabels.Add(new DeviceAreaLabel(world.DeviceId, area, "Seeded"));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Detaching_and_deleting_a_source_captures_the_device_it_belonged_to()
    {
        var device = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var first = new DeviceSource(world.PluginInstanceId, $"detach-a-{device:N}", "Light", null, Later);
            var second = new DeviceSource(world.PluginInstanceId, $"detach-b-{device:N}", "Light", null, Later);
            var logical = new LogicalDevice(device, "Light", "Two sources", null, first, Later);
            logical.AttachSource(second, Later.AddMinutes(1));
            db.LogicalDevices.Add(logical);
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedAsync(async db =>
        {
            var logical = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == device);
            var detached = logical.DetachSource(logical.Sources.Last().Id, Later.AddHours(1));
            db.DeviceSources.Remove(detached);
            await db.SaveChangesAsync();
        });

        entries.Should().BeEquivalentTo(
            [("device", device.ToString()), ("device", "")],
            "the original values name the device the reconciler must reload; the current ones have no owner, and \"\" names none");
    }

    private static string NewPoolId() => $"captured-pool-{Guid.NewGuid():N}"[..40];

    private async Task<string> SeedPoolAsync()
    {
        var id = NewPoolId();
        await using var seed = world.Scope();
        var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Add(new PluginPool(id, "Seeded pool", "seeded-hash", Later));
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Saving_an_added_pool_row_captures_it_by_its_id()
    {
        var id = NewPoolId();

        var entries = await world.CapturedAsync(async db =>
        {
            db.Add(new PluginPool(id, "Added pool", "added-hash", Later));
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([("plugin_pool", id)], "a pool row was added");
    }

    [Fact]
    public async Task Replacing_the_token_hash_of_a_pool_captures_it()
    {
        var id = await SeedPoolAsync();

        var entries = await world.CapturedAsync(async db =>
        {
            var pool = await db.PluginPools.SingleAsync(p => p.Id == id);
            pool.ReplaceTokenHash("replaced-hash");
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([("plugin_pool", id)], "the hash is what a session is admitted with");
    }

    [Fact]
    public async Task Renaming_a_pool_captures_nothing_because_no_replica_keeps_its_name()
    {
        var id = await SeedPoolAsync();

        var entries = await world.CapturedAsync(async db =>
        {
            var pool = await db.PluginPools.SingleAsync(p => p.Id == id);
            pool.Rename("Renamed pool");
            await db.SaveChangesAsync();
        });

        entries.Should().BeEmpty("only the id and the token hash are captured");
    }

    [Fact]
    public async Task Removing_a_pool_row_captures_it()
    {
        var id = await SeedPoolAsync();

        var entries = await world.CapturedAsync(async db =>
        {
            db.PluginPools.Remove(await db.PluginPools.SingleAsync(p => p.Id == id));
            await db.SaveChangesAsync();
        });

        entries.Should().Equal([("plugin_pool", id)], "every replica has to learn that the pool is gone");
    }

    [Fact]
    public async Task Saving_an_entity_nobody_maps_captures_nothing()
    {
        var entries = await world.CapturedAsync(async db =>
        {
            db.AutomationFolders.Add(new AutomationFolder(Guid.NewGuid(), "Unmapped", null, null, world.UserId, Later));
            db.BlockedEgressEvents.Add(new BlockedEgressEvent(
                Guid.NewGuid(), "blocked.example.org", 443, "https", null, "NotAllowlisted", "test", null, null, null, null, Later, Later, 1));
            await db.SaveChangesAsync();
        });

        entries.Should().BeEmpty("neither a folder nor a blocked-request event feeds a derived cache");
    }

    private async Task ChangeAsync(ReeveDbContext db, ChangeCase change)
    {
        var entity = await change.Load(world, db);
        var property = db.Entry(entity).Property(change.Column);
        property.CurrentValue = Different(property);
        await db.SaveChangesAsync();
    }

    private static object? Different(PropertyEntry property)
    {
        var clr = property.Metadata.ClrType;
        var type = Nullable.GetUnderlyingType(clr) ?? clr;
        var current = property.CurrentValue;
        if (type == typeof(bool))
        {
            return !(current as bool? ?? false);
        }

        if (type == typeof(int))
        {
            return (current as int? ?? 0) + 1;
        }

        if (type == typeof(Guid))
        {
            return Guid.NewGuid();
        }

        if (type == typeof(DateTimeOffset))
        {
            return Later;
        }

        if (type.IsEnum)
        {
            return Enum.GetValues(type).Cast<object>().First(value => !value.Equals(current));
        }

        if (type == typeof(string))
        {
            return property.Metadata.Name.EndsWith("Json", StringComparison.Ordinal)
                ? $$"""{"changed":"{{Guid.NewGuid():N}}"}"""
                : $"{current}x";
        }

        throw new NotSupportedException($"No different value is chosen for {property.Metadata.Name} of {type.Name}.");
    }
}
