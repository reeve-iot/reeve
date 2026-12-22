using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

[Collection("InfrastructureIntegration")]
public sealed class ConfigChangeInterceptorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Moment = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid deviceId = Guid.NewGuid();
    private readonly Guid pluginInstanceId = Guid.NewGuid();
    private readonly Guid sceneId = Guid.NewGuid();
    private readonly Guid userId = Guid.NewGuid();
    private readonly RecordedChanges changes = new();
    private string connectionString = null!;

    public async ValueTask InitializeAsync()
    {
        var database = $"config_watch_{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(database);
        db.Users.Add(new User(userId, $"user_{userId:N}", "Watched", null, UserStatus.Active, false));
        db.PluginInstances.Add(new PluginInstance(pluginInstanceId, "watched-plugin", "Watched", true, Moment));
        await db.SaveChangesAsync();
        db.LogicalDevices.Add(new LogicalDevice(
            deviceId, "Light", "Lamp", null, new DeviceSource(pluginInstanceId, "lamp", "Light", null, Moment), Moment));
        db.Scenes.Add(new Scene(sceneId, "Evening", null, null, null, true, userId, Moment));
        await db.SaveChangesAsync();
        connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(database);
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

        await db.Database.SqlQueryRaw<string>(
            "UPDATE core.logical_devices SET \"FriendlyName\" = 'Returned lamp' RETURNING \"FriendlyName\" AS \"Value\"").ToListAsync();
        changes.Taken().Should().Equal((ConfigGroup.Devices, "Returned lamp"));
    }

    [Fact]
    public async Task A_removed_workflow_is_announced_through_the_workflow_context()
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Watched", null, SeededWorkflow.StartOnly, null, null, true, userId, Moment);
        await using (var seeding = Open())
        {
            await seeding.SeedWorkflowAsync(workflow);
        }

        changes.Taken();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString).AddInterceptors(Interceptor())))
            .AddPostgreSqlSchema();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        await db.Workflows.Where(row => row.Id == workflow.Id).ExecuteUpdateAsync(row => row.SetProperty(entity => entity.Name, "Renamed"));
        changes.Taken().Should().BeEmpty();

        await db.Workflows.Where(row => row.Id == workflow.Id).ExecuteUpdateAsync(
            row => row.SetProperty(entity => entity.CurrentVersionId, (Guid?)null).SetProperty(entity => entity.DraftVersionId, (Guid?)null));
        await db.WorkflowVersions.Where(row => row.WorkflowId == workflow.Id).ExecuteDeleteAsync();
        await db.Workflows.Where(row => row.Id == workflow.Id).ExecuteDeleteAsync();
        changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Workflows);
    }

    [Fact]
    public async Task A_workflow_removed_in_a_scope_enlisted_in_the_host_is_announced_when_the_host_commits()
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Watched", null, SeededWorkflow.StartOnly, null, null, true, userId, Moment);
        await using (var seeding = Open())
        {
            await seeding.SeedWorkflowAsync(workflow);
        }

        changes.Taken();
        var interceptor = Interceptor();
        await using var host = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors(interceptor).Options);
        await using var workflows = new WorkflowDbContext(
            new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(host.Database.GetDbConnection()).AddInterceptors(interceptor).Options);
        await using var transaction = await host.Database.BeginTransactionAsync();
        await using (var scope = await new ReeveWorkflowEditorTransaction(host, workflows).BeginAsync())
        {
            await workflows.Workflows.Where(row => row.Id == workflow.Id).ExecuteUpdateAsync(
                row => row.SetProperty(entity => entity.CurrentVersionId, (Guid?)null).SetProperty(entity => entity.DraftVersionId, (Guid?)null));
            await workflows.WorkflowVersions.Where(row => row.WorkflowId == workflow.Id).ExecuteDeleteAsync();
            await workflows.Workflows.Where(row => row.Id == workflow.Id).ExecuteDeleteAsync();
            await scope.CommitAsync();
        }

        changes.Taken().Should().BeEmpty();
        await transaction.CommitAsync();
        changes.Taken().Select(change => change.Group).Should().Equal(ConfigGroup.Workflows);
    }

    [Fact]
    public async Task A_failing_announcement_does_not_fail_the_save()
    {
        changes.Read = () => throw new InvalidOperationException("The bus is away.");
        await using var db = Open();

        await RenameAsync(db, "Saved lamp");

        (await StoredNameAsync()).Should().Be("Saved lamp");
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
        return await db.LogicalDevices.Where(row => row.Id == deviceId).Select(row => row.FriendlyName).SingleAsync();
    }

    private ReeveDbContext Open(params IInterceptor[] more) => new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors([Interceptor(), .. more]).Options);

    private ConfigChangeInterceptor Interceptor() => new(() => changes, NullLogger<ConfigChangeInterceptor>.Instance);

    private sealed class LostAnswer : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
            eventData.CommandSource is CommandSource.SaveChanges
                ? throw new InvalidOperationException("the answer was lost")
                : ValueTask.FromResult(result);
    }

    private sealed class RecordedChanges : IConfigChanges
    {
        private readonly ConcurrentQueue<(ConfigGroup Group, string Name)> published = new();

        public Func<Task<string>> Read { get; set; } = null!;

        public async Task PublishAsync(ConfigGroup group, CancellationToken ct) => published.Enqueue((group, await Read()));

        public IReadOnlyList<(ConfigGroup Group, string Name)> Taken()
        {
            var taken = published.ToArray();
            published.Clear();
            return taken;
        }
    }
}
