using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

[Collection("InfrastructureIntegration")]
public sealed class ChangeInterceptorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Moment = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid deviceId = Guid.NewGuid();
    private readonly Guid pluginInstanceId = Guid.NewGuid();
    private readonly Guid sceneId = Guid.NewGuid();
    private readonly Guid userId = Guid.NewGuid();
    private readonly RecordedChanges changes = new();
    private readonly string databaseName = $"config_watch_{Guid.NewGuid():N}";
    private string connectionString = null!;

    public async ValueTask InitializeAsync()
    {
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        db.Users.Add(new User(userId, $"user_{userId:N}", "Watched", null, UserStatus.Active, false));
        db.PluginInstances.Add(new PluginInstance(pluginInstanceId, "watched-plugin", "Watched", true, Moment));
        await db.SaveChangesAsync();
        db.LogicalDevices.Add(new LogicalDevice(
            deviceId, "Light", "Lamp", null, new DeviceSource(pluginInstanceId, "lamp", "Light", null, Moment), Moment));
        db.Scenes.Add(new Scene(sceneId, "Evening", null, null, null, true, userId, Moment));
        await db.SaveChangesAsync();
        connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(databaseName);
        changes.Read = async () => await StoredNameAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_save_is_announced_once_it_is_visible_to_others()
    {
        await using var db = Open();
        await RenameAsync(db, "Desk lamp");

        changes.Taken().Should().Equal((ConfigGroup.Devices, "Desk lamp"));
    }

    [Fact]
    public async Task A_rename_of_a_plugin_instance_is_announced_to_the_plugin_configuration()
    {
        await using var db = Open();
        var instance = await db.PluginInstances.SingleAsync(row => row.Id == pluginInstanceId);

        instance.UpdateDisplayName("Shelf", Moment.AddDays(1));
        await db.SaveChangesAsync();

        changes.Taken().Select(change => change.Group).Should().Contain(ConfigGroup.Plugins);
    }

    [Fact]
    public async Task A_save_of_an_unwatched_property_is_not_announced()
    {
        await using var db = Open();
        var instance = await db.PluginInstances.SingleAsync(row => row.Id == pluginInstanceId);
        db.Entry(instance).Property(row => row.UpdatedAtUtc).CurrentValue = Moment.AddDays(1);
        await db.SaveChangesAsync();

        changes.Taken().Should().BeEmpty();
    }

    [Fact]
    public async Task Writes_inside_a_transaction_are_announced_together_after_the_commit()
    {
        await using var db = Open();
        db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), userId, deviceId, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0)));
        await db.SaveChangesAsync();
        changes.Taken();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await RenameAsync(db, "Hall lamp");
        await db.PluginInstances.ExecuteUpdateAsync(row => row.SetProperty(entity => entity.IsEnabled, false));
        await db.DeviceAccessTimeWindows.ExecuteDeleteAsync();
        changes.Taken().Should().BeEmpty();

        await transaction.CommitAsync();

        changes.Taken().Should().BeEquivalentTo(
            [(ConfigGroup.Devices, "Hall lamp"), (ConfigGroup.Plugins, "Hall lamp"), (ConfigGroup.Access, "Hall lamp")]);
    }

    [Fact]
    public async Task A_rolled_back_write_is_not_announced()
    {
        await using var db = Open();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await RenameAsync(db, "Never");
            await transaction.RollbackAsync();
        }

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await transaction.CommitAsync();
        }

        changes.Taken().Should().BeEmpty();
    }

    [Fact]
    public async Task A_transaction_dropped_without_a_commit_announces_nothing_with_the_next_one()
    {
        await using var db = Open();
        await db.Database.OpenConnectionAsync();
        changes.Announced();
        DbTransaction dropped;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            dropped = transaction.GetDbTransaction();
            await RenameAsync(db, "Never");
        }

        await using var next = await db.Database.BeginTransactionAsync();
        next.GetDbTransaction().Should().BeSameAs(dropped);
        await db.Scenes.ExecuteUpdateAsync(row => row.SetProperty(scene => scene.Name, "Night"));
        await next.CommitAsync();

        changes.Announced().Should().Equal(new Change(ChangeKind.Scene));
        changes.Taken().Select(change => change.Group).Should().NotContain(ConfigGroup.Devices);
    }

    [Fact]
    public async Task A_save_whose_outcome_is_unknown_is_announced()
    {
        await using var db = Open(new LostAnswer());

        await FluentActions.Awaiting(() => RenameAsync(db, "Attic lamp")).Should().ThrowAsync<DbUpdateException>();

        IReadOnlyList<(ConfigGroup, string)> taken = [];
        await Spin.UntilAsync(() => (taken = changes.Taken()).Count > 0, TimeSpan.FromSeconds(30));
        taken.Should().Equal((ConfigGroup.Devices, "Attic lamp"));
    }

    [Fact]
    public async Task A_bulk_update_is_announced_only_when_it_writes_a_watched_column()
    {
        await using var db = Open();

        await db.LogicalDevices.ExecuteUpdateAsync(row => row.SetProperty(device => device.UpdatedAtUtc, Moment.AddDays(1)));
        await db.DeviceSources.Where(source => source.ExternalId == "lamp")
            .ExecuteUpdateAsync(row => row.SetProperty(source => source.Health, SourceHealth.Offline));
        changes.Taken().Should().BeEmpty();

        await db.LogicalDevices.ExecuteUpdateAsync(row => row.SetProperty(device => device.FriendlyName, "Bulk lamp"));
        changes.Taken().Should().Equal((ConfigGroup.Devices, "Bulk lamp"));
    }

    [Fact]
    public async Task A_write_that_answers_rows_is_announced()
    {
        await using var db = Open();
        var store = new SqlDeviceExposureMetadataStore(db);

        await store.SetKeyAsync(deviceId, pluginInstanceId, "isExposed", "true", Moment, CancellationToken.None);
        changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Matter);

        await db.WritingAsync(RenameOfDevices, () => db.Database.SqlQueryRaw<string>(
            "UPDATE core.logical_devices SET \"FriendlyName\" = 'Returned lamp' RETURNING \"FriendlyName\" AS \"Value\"").ToListAsync());
        changes.Taken().Should().Equal((ConfigGroup.Devices, "Returned lamp"));
    }

    [Fact]
    public async Task A_bulk_delete_of_a_device_announces_what_its_foreign_keys_change()
    {
        await using var db = Open();

        await db.LogicalDevices.Where(device => device.Id == deviceId).ExecuteDeleteAsync();

        await AnnouncedAsync(ConfigGroup.Devices, ConfigGroup.Access, ConfigGroup.Helpers, ConfigGroup.References);
    }

    [Fact]
    public async Task A_tracked_delete_of_a_device_announces_what_its_foreign_keys_change()
    {
        await using var db = Open();

        db.LogicalDevices.Remove(await db.LogicalDevices.SingleAsync(device => device.Id == deviceId));
        await db.SaveChangesAsync();

        await AnnouncedAsync(ConfigGroup.Devices, ConfigGroup.Access, ConfigGroup.Helpers, ConfigGroup.References);
    }

    [Fact]
    public async Task A_bulk_statement_that_matches_no_row_is_not_announced()
    {
        await using var db = Open();

        await db.LogicalDevices.Where(device => device.Id == Guid.Empty)
            .ExecuteUpdateAsync(row => row.SetProperty(device => device.FriendlyName, "Nobody"));
        await db.LogicalDevices.Where(device => device.Id == Guid.Empty).ExecuteDeleteAsync();

        changes.Taken().Should().BeEmpty();
    }

    [Fact]
    public async Task A_query_that_EF_has_compiled_already_is_announced_again()
    {
        for (var run = 0; run < 2; run++)
        {
            await using var db = Open();

            await db.LogicalDevices.Where(device => device.Id == deviceId)
                .ExecuteUpdateAsync(row => row.SetProperty(device => device.FriendlyName, "Same lamp"));

            changes.Taken().Should().Equal((ConfigGroup.Devices, "Same lamp"));
        }
    }

    [Fact]
    public async Task Setters_chosen_at_run_time_decide_what_is_announced()
    {
        await using var db = Open();
        foreach (var rename in new[] { true, false, true })
        {
            await db.LogicalDevices.ExecuteUpdateAsync(row =>
            {
                if (rename)
                {
                    row.SetProperty(device => device.FriendlyName, "Chosen lamp");
                }
                else
                {
                    row.SetProperty(device => device.UpdatedAtUtc, Moment.AddDays(1));
                }
            });

            changes.Taken().Select(change => change.Group).Should().Equal(rename ? [ConfigGroup.Devices] : []);
        }
    }

    [Fact]
    public async Task A_property_named_through_EF_Property_is_announced()
    {
        await using var db = Open();

        await db.LogicalDevices.ExecuteUpdateAsync(
            row => row.SetProperty(device => EF.Property<string>(device, "FriendlyName"), "Named lamp"));

        changes.Taken().Should().Equal((ConfigGroup.Devices, "Named lamp"));
    }

    [Fact]
    public async Task A_bulk_statement_whose_entity_cannot_be_told_is_refused()
    {
        await using var db = Open();

        await FluentActions.Awaiting(() => db.LogicalDevices.Select(device => new { Device = device })
                .ExecuteUpdateAsync(row => row.SetProperty(wrapped => wrapped.Device.FriendlyName, "Wrapped")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not an entity*");

        (await StoredNameAsync()).Should().Be("Lamp");
    }

    [Fact]
    public async Task A_setter_named_at_run_time_runs_on_an_entity_no_rule_watches()
    {
        await using var db = Open();
        var name = nameof(AuditEntry.EventType);

        await db.Set<AuditEntry>().ExecuteUpdateAsync(row => row.SetProperty(entry => EF.Property<string>(entry, name), "renamed"));

        changes.Taken().Should().BeEmpty();
    }

    [Fact]
    public async Task A_declared_statement_is_announced_and_the_next_one_of_the_context_is_not()
    {
        await using var db = Open();

        await db.WritingAsync(RenameOfDevices, () => db.Database.ExecuteSqlAsync(
            $"""UPDATE core.logical_devices SET "FriendlyName" = 'Declared lamp' WHERE "Id" = {deviceId}"""));
        changes.Taken().Should().Equal((ConfigGroup.Devices, "Declared lamp"));

        await db.Database.ExecuteSqlAsync($"SELECT 1");
        changes.Taken().Should().BeEmpty();
    }

    [Fact]
    public async Task A_declaration_ends_with_a_failed_write_and_cannot_be_nested()
    {
        await using var db = Open();

        await FluentActions.Awaiting(() => db.WritingAsync(
                ConfigGroup.Devices, () => db.Database.ExecuteSqlRawAsync("SELECT 1 FROM nowhere")))
            .Should().ThrowAsync<PostgresException>();
        await db.Database.ExecuteSqlAsync($"SELECT 1");
        changes.Taken().Should().BeEmpty();

        await FluentActions.Awaiting(() => db.WritingAsync(
                ConfigGroup.Devices, () => db.WritingAsync(ConfigGroup.Matter, () => Task.CompletedTask)))
            .Should().ThrowAsync<InvalidOperationException>();
        await db.WritingAsync(ConfigGroup.Devices, () => Task.CompletedTask);
    }

    [Fact]
    public async Task A_declared_write_is_announced_after_the_commit_and_never_after_a_rollback()
    {
        await using var db = Open();
        var store = new SqlDeviceExposureMetadataStore(db);

        await using (await db.Database.BeginTransactionAsync())
        {
            await store.SetKeyAsync(deviceId, pluginInstanceId, "isExposed", "true", Moment, CancellationToken.None);
        }

        changes.Taken().Should().BeEmpty();

        await using var transaction = await db.Database.BeginTransactionAsync();
        await store.SetKeyAsync(deviceId, pluginInstanceId, "isExposed", "true", Moment, CancellationToken.None);
        changes.Taken().Should().BeEmpty();
        await transaction.CommitAsync();

        changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Matter);
    }

    [Fact]
    public async Task A_row_that_joins_a_write_of_the_workflow_editor_is_announced_together_with_it_or_not_at_all()
    {
        var announced = new List<(ChangeSet Changes, bool Stored)>();
        var channel = Substitute.For<IChangeChannel>();
        channel.PublishAsync(Arg.Any<ChangeSet>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await using var observer = Open();
            announced.Add((call.Arg<ChangeSet>(), await observer.WorkflowEnabledStates.AnyAsync()));
        });
        var interceptor = new ChangeInterceptor(() => channel, NullLogger<ChangeInterceptor>.Instance);
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString).UseTimescaleDb().AddChangeInterceptor(interceptor).Options);
        await using var workflowDb = WorkflowContextForTests.Over(connectionString, interceptor, BulkWriteTagger.Shared);
        var companions = new WorkflowWriteCompanionSlot();
        var editor = WorkflowContextForTests.EditorFor(
            db, new WorkflowBlockRegistry([], [], true),
            transaction: new ReeveWorkflowEditorTransaction(db, workflowDb, companions), workflowContext: workflowDb);
        using var accompanied = companions.Accompany(new SwitchRowOfNewWorkflow(db, workflowDb, enabled: true));
        var create = () => editor.CreateAsync(userId, new CreateWorkflowRequest(
            "Night", null, SeededWorkflow.StartOnly, null, null, null, null, null, null, null, null, null));

        await RefusingTrigger.RefuseAsync(db, "INSERT", "automation.workflow_enabled_states");
        await RefusingTrigger.ShouldBeRefusedAsync(create);
        await RefusingTrigger.AllowAsync(db, "automation.workflow_enabled_states");
        announced.Should().BeEmpty();

        var created = await create();

        var (changesOfBoth, stored) = announced
            .Where(item => item.Changes.EntitiesOf(ConfigGroup.Workflows)!.Contains(typeof(WorkflowEnabledState)))
            .Should().ContainSingle().Subject;
        stored.Should().BeTrue();
        changesOfBoth.EntitiesOf(ConfigGroup.Workflows).Should().BeEquivalentTo(
            [typeof(ReeveWorkflow.Core.Model.Workflow), typeof(WorkflowEnabledState)]);
        changesOfBoth.Changes.Should().Contain(new Change(ChangeKind.Workflow, created.Workflow.Id));
    }

    [Fact]
    public async Task An_upsert_of_a_runtime_setting_writes_the_row_and_announces_it_whether_or_not_the_row_exists()
    {
        await using var db = Open();
        var store = new RuntimeSettingsStore(
            db, new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider), new KnownSecretRegistry());

        foreach (var value in new[] { "first", "second" })
        {
            await store.SetAsync("watched", "key", value);

            changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Workloads);
            (await store.GetAsync<string>("watched", "key")).Should().Be(value);
        }
    }

    [Fact]
    public async Task An_upsert_of_a_provider_location_writes_the_row_and_announces_it_whether_or_not_the_row_exists()
    {
        await using var db = Open();

        foreach (var value in new[] { """{"n": 1}""", """{"n": 2}""" })
        {
            await ProviderLocationLedger.UpsertAsync(db, "key", value, Moment, CancellationToken.None);

            changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Workloads);
            (await db.RuntimeSettings.AsNoTracking().SingleAsync(row => row.Key == "key")).Value.Should().Be(value);
        }
    }

    [Fact]
    public async Task An_upsert_of_a_scene_export_writes_the_row_and_announces_it_whether_or_not_the_row_exists()
    {
        await using var db = Open();

        foreach (var exposed in new[] { true, false })
        {
            await SceneBridgeExposureStore.UpsertAsync(db, sceneId, exposed, CancellationToken.None);

            changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Matter);
            (await db.SceneBridgeExposures.AsNoTracking().SingleAsync()).IsExposed.Should().Be(exposed);
        }
    }

    [Fact]
    public async Task Every_way_to_run_an_upsert_announces_the_groups_of_the_entity()
    {
        await using var db = Open();
        var exposure = new SceneBridgeExposure(sceneId, true);

        db.SceneBridgeExposures.Upsert(exposure).On(row => row.SceneId).Run();
        db.SceneBridgeExposures.Upsert(exposure).On(row => row.SceneId).RunAndReturn();
        await db.SceneBridgeExposures.Upsert(exposure).On(row => row.SceneId).RunAndReturnAsync();

        changes.Taken().Select(change => change.Group).Should()
            .Equal(ConfigGroup.Matter, ConfigGroup.Matter, ConfigGroup.Matter);
    }

    [Fact]
    public async Task A_failing_announcement_does_not_fail_the_save()
    {
        changes.Read = () => throw new InvalidOperationException("The bus is away.");
        await using var db = Open();

        await RenameAsync(db, "Saved lamp");

        (await StoredNameAsync()).Should().Be("Saved lamp");
    }

    [Fact]
    public async Task A_tracked_save_names_the_row_it_changed()
    {
        await using var db = Open();
        changes.Announced();

        await RenameAsync(db, "Desk lamp");

        changes.Announced().Should().Equal(new Change(ChangeKind.Device, deviceId));
    }

    [Fact]
    public async Task Changes_of_a_transaction_are_announced_together_after_the_commit()
    {
        await using var db = Open();
        changes.Announced();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await RenameAsync(db, "Hall lamp");
        await RenameAsync(db, "Porch lamp");
        await db.Scenes.ExecuteUpdateAsync(row => row.SetProperty(scene => scene.Name, "Night"));
        changes.Announced().Should().BeEmpty();

        await transaction.CommitAsync();

        changes.Announced().Should().BeEquivalentTo([new Change(ChangeKind.Device, deviceId), new Change(ChangeKind.Scene)]);
    }

    [Fact]
    public async Task A_write_undone_to_a_savepoint_is_still_announced_with_the_commit()
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await transaction.CreateSavepointAsync("before");
        await RenameAsync(db, "Never");
        await transaction.RollbackToSavepointAsync("before");

        await transaction.CommitAsync();

        changes.Taken().Should().Equal((ConfigGroup.Devices, "Lamp"));
    }

    [Fact]
    public async Task A_declaration_says_which_rows_a_statement_changed()
    {
        await using var db = Open();
        changes.Announced();

        await new SqlDeviceExposureMetadataStore(db)
            .SetKeyAsync(deviceId, pluginInstanceId, "isExposed", "true", Moment, CancellationToken.None);

        changes.Announced().Should().Equal(new Change(ChangeKind.MatterExposure, deviceId));
    }

    [Fact]
    public async Task A_declaration_wins_over_what_a_bulk_statement_can_tell()
    {
        await using var db = Open();
        changes.Announced();

        await db.WritingAsync(RenameOfDevices, () => db.LogicalDevices.Where(device => device.Id == deviceId)
            .ExecuteUpdateAsync(row => row.SetProperty(device => device.FriendlyName, "Named lamp")));

        changes.Announced().Should().Equal(new Change(ChangeKind.Device, deviceId));
    }

    [Fact]
    public async Task An_upsert_names_the_row_it_wrote()
    {
        await using var db = Open();
        changes.Announced();

        await SceneBridgeExposureStore.UpsertAsync(db, sceneId, true, CancellationToken.None);

        changes.Announced().Should().Equal(new Change(ChangeKind.Scene, sceneId));
    }

    private ChangeSet RenameOfDevices => ChangeSet.Of(ConfigGroup.Devices).With(new Change(ChangeKind.Device, deviceId));

    private async Task AnnouncedAsync(params ConfigGroup[] groups)
    {
        var announced = new HashSet<ConfigGroup>();
        await Spin.UntilAsync(
            () =>
            {
                announced.UnionWith(changes.Taken().Select(change => change.Group));
                return groups.All(announced.Contains);
            },
            TimeSpan.FromSeconds(30));
        announced.Should().Contain(groups);
    }

    private async Task RenameAsync(ReeveDbContext db, string name)
    {
        var device = await db.LogicalDevices.SingleAsync(row => row.Id == deviceId);
        db.Entry(device).Property(row => row.FriendlyName).CurrentValue = name;
        await db.SaveChangesAsync();
    }

    private async Task<string> StoredNameAsync()
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().Options);
        return await db.LogicalDevices.Where(row => row.Id == deviceId).Select(row => row.FriendlyName).SingleOrDefaultAsync() ?? string.Empty;
    }

    private ReeveDbContext Open(params IInterceptor[] more)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>();
        options.UseNpgsql(connectionString).UseTimescaleDb().AddChangeInterceptor(Interceptor());
        options.AddInterceptors(more);
        return new ReeveDbContext(options.Options);
    }

    private ChangeInterceptor Interceptor() => new(() => changes, NullLogger<ChangeInterceptor>.Instance);

    internal sealed class LostAnswer : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
            eventData.CommandSource is CommandSource.SaveChanges
                ? throw new InvalidOperationException("the answer was lost")
                : ValueTask.FromResult(result);
    }

    private sealed class RecordedChanges : IChangeChannel
    {
        private readonly ConcurrentQueue<(ConfigGroup Group, string Name)> published = new();
        private readonly ConcurrentQueue<Change> announced = new();

        public Func<Task<string>> Read { get; set; } = null!;

        public async Task PublishAsync(ChangeSet changes, CancellationToken ct)
        {
            foreach (var change in changes.Changes)
            {
                announced.Enqueue(change);
            }

            foreach (var group in changes.Groups)
            {
                published.Enqueue((group, await Read()));
            }
        }

        public IReadOnlyList<Change> Announced()
        {
            var taken = announced.ToArray();
            announced.Clear();
            return taken;
        }

        public IReadOnlyList<(ConfigGroup Group, string Name)> Taken()
        {
            var taken = published.ToArray();
            published.Clear();
            return taken;
        }
    }
}
