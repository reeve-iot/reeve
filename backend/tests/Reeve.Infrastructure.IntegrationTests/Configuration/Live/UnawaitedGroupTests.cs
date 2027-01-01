using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading.Channels;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Deployments;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed class UnawaitedGroupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private readonly RecordedGroups groups = new();
    private readonly SavedGroups saved = new();
    private readonly CommandGroups commands = new();
    private ServiceProvider services = null!;

    public async ValueTask InitializeAsync()
    {
        var name = $"live_groups_{Guid.NewGuid():N}";
        await using (var database = await TestDbContextFactory.CreateAsync(name))
        {
            await using var workloads = WorkloadsTestContext.For(database);
        }

        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        var collection = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = connectionString })
                .Build())
            .AddSingleton<ConfigurationDatabase>()
            .AddSingleton<IChangeChannel>(groups)
            .AddSingleton(new WorkloadsStoreOptions())
            .AddDbContext<ReeveDbContext>((provider, options) => options.UseNpgsql(connectionString).UseTimescaleDb()
                .AddInterceptors([saved, commands, .. provider.GetServices<IInterceptor>()]))
            .AddDbContext<WorkloadsDbContext>(options => options.UseNpgsql(connectionString).AddInterceptors(commands))
            .AddDbContext<WorkflowDbContext>((provider, options) => options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema()
                .AddInterceptors([saved, commands, .. provider.GetServices<IInterceptor>()]))
            .AddChangeWatch()
            .AddAlertsConfigGroup()
            .AddDeploymentsConfigGroup()
            .AddDeliveriesConfigGroup()
            .AddUpkeepConfigGroup()
            .AddReferencesConfigGroup();
        services = collection.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync() => await services.DisposeAsync();

    [Fact]
    public async Task A_repeated_raise_announces_nothing_while_a_reworded_a_new_a_snoozed_or_a_cleared_alert_changes_the_state()
    {
        await RaiseAsync("first");
        var raised = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        saved.Taken();

        await RaiseAsync("first");

        saved.Taken().Should().BeEmpty();
        (await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts)).Should().BeSameAs(raised);

        await RaiseAsync("first", "The change waits for a restart.");
        saved.Taken().Should().Contain(ConfigGroup.Alerts);
        var reworded = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        reworded.Open(["configuration.pending"]).Should().ContainSingle().Which.Message.Should().Be("The change waits for a restart.");

        await RaiseAsync("second");
        var added = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        added.Open(["configuration.pending"]).Should().HaveCount(2);

        await WithRegistryAsync(registry => registry.SnoozeAsync(Fingerprint("first").Hash, TimeSpan.FromHours(1), null, null, Now));
        var snoozed = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        snoozed.NextSnoozeEndUtc.Should().Be(Now.AddHours(1));

        await WithRegistryAsync(registry => registry.ClearAsync(Fingerprint("second").Hash, Now.AddMinutes(1)));
        var cleared = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        cleared.Open(["configuration.pending"]).Should().NotContain(alert => alert.Fingerprint == Fingerprint("second").Hash);
    }

    [Fact]
    public async Task A_workload_row_changed_through_the_engines_context_changes_the_deployments_state()
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "a-module", "a-workload", Now);
        await using var scope = services.CreateAsyncScope();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();

        workloads.WorkloadInstances.Add(row);
        await workloads.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Deployments);
        (await LoadedAsync<DeploymentState>(ConfigGroup.Deployments)).Workload(row.Id)!.FailureMessage.Should().BeNull();

        await workloads.WorkloadInstances.ExecuteUpdateAsync(update => update
            .SetProperty(entity => entity.State, WorkloadInstanceState.Failed)
            .SetProperty(entity => entity.StateMessage, "no image"));
        await groups.NextAsync(ConfigGroup.Deployments);

        var failed = (await LoadedAsync<DeploymentState>(ConfigGroup.Deployments)).Workload(row.Id)!;
        failed.State.Should().Be(WorkloadInstanceState.Failed);
        failed.FailureMessage.Should().Be("no image");
    }

    [Fact]
    public async Task The_writer_of_an_alert_a_workload_row_an_outbox_row_or_an_operation_does_not_wait_for_the_reload()
    {
        await using var seeding = services.CreateAsyncScope();
        var db = seeding.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (sink, notification) = await SeedNotificationAsync(db);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = Substitute.For<IClusterBus>();
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<ChangeMessage>(), Arg.Any<CancellationToken>()).Returns(held.Task);
        var snapshots = new[]
        {
            ConfigGroup.Alerts, ConfigGroup.Deployments, ConfigGroup.Deliveries, ConfigGroup.Upkeep, ConfigGroup.References,
        }.Select(group => new HeldSnapshot(group, held.Task)).ToList();
        groups.Through(new ChangeChannel(snapshots, [], [], [], bus, new FakeTimeProvider(), NullLogger<ChangeChannel>.Instance));

        await RaiseAsync("first").WaitAsync(Hang);
        await using var scope = services.CreateAsyncScope();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "a-module", "a-workload", Now));
        await workloads.SaveChangesAsync().WaitAsync(Hang);
        db.AlertDeliveryOutbox.Add(PendingRow(sink, notification));
        await db.SaveChangesAsync().WaitAsync(Hang);
        db.PluginOperations.Add(Operation());
        await db.SaveChangesAsync().WaitAsync(Hang);

        bus.ReceivedCalls().Should().NotBeEmpty();
        foreach (var group in new[] { ConfigGroup.Alerts, ConfigGroup.Deployments, ConfigGroup.Deliveries, ConfigGroup.Upkeep })
        {
            await snapshots.Single(snapshot => snapshot.Group == group).Asked.WaitAsync(Hang);
        }

        held.SetResult();
    }

    [Fact]
    public async Task An_outbox_row_is_pending_until_it_is_completed_and_a_claim_or_a_retry_announces_nothing()
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (sink, notification) = await SeedNotificationAsync(db);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeFalse();

        db.AlertDeliveryOutbox.Add(PendingRow(sink, notification));
        (await GroupsWrittenByAsync(() => db.SaveChangesAsync())).Should().Contain(ConfigGroup.Deliveries);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeTrue();

        var outbox = new EfAlertDeliveryOutbox(db);
        commands.Taken();
        var claimed = (await outbox.ClaimAsync([sink], [])).Single();
        await outbox.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value);
        await outbox.RescheduleAsync(claimed.Id, claimed.ClaimToken.Value, TimeSpan.Zero, new IOException("no answer"));
        var sent = commands.Taken();
        sent.Should().NotBeEmpty();
        sent.SelectMany(groups => groups).Should().NotContain(ConfigGroup.Deliveries);

        var again = (await outbox.ClaimAsync([sink], [])).Single();
        (await GroupsWrittenByAsync(() => outbox.MarkSentAsync(again.Id, again.ClaimToken!.Value))).Should().Contain(ConfigGroup.Deliveries);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeFalse();
    }

    [Theory]
    [InlineData("plugin instance")]
    [InlineData("alert")]
    [InlineData("user notification")]
    [InlineData("user")]
    public async Task No_outbox_row_is_pending_once_what_it_belongs_to_is_deleted(string deleted)
    {
        await RaiseAsync("first");
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (sink, notification) = await SeedNotificationAsync(db);
        var alert = await db.AlertRows.SingleAsync();
        var row = PendingRow(sink, notification);
        if (deleted == "alert")
        {
            row.UserNotificationId = null;
            row.AlertId = alert.Id;
        }

        db.AlertDeliveryOutbox.Add(row);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeTrue();

        var written = await GroupsWrittenByAsync(async () =>
        {
            switch (deleted)
            {
                case "plugin instance":
                    db.PluginInstances.Remove(await db.PluginInstances.SingleAsync(instance => instance.Id == sink));
                    break;
                case "alert":
                    db.AlertRows.Remove(alert);
                    break;
                case "user notification":
                    await db.UserNotifications.ExecuteDeleteAsync();
                    break;
                default:
                    db.Users.Remove(await db.Users.SingleAsync(user => user.UserName == "reader"));
                    break;
            }

            await db.SaveChangesAsync();
        });

        written.Should().Contain(ConfigGroup.Deliveries);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeFalse();
    }

    [Fact]
    public async Task Upkeep_state_follows_operations_ended_updates_onboarding_and_trusted_keys()
    {
        var instance = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        db.SeedPluginInstance(instance);
        var idle = await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep);
        (idle.OperationsOpen, idle.OnboardingOpen, idle.EndedUpdates.Count).Should().Be((false, false, 0));

        db.PluginOperations.Add(Operation());
        await db.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OperationsOpen.Should().BeTrue();

        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), instance, "1.0.0", "2.0.0", DateTimeOffset.UtcNow));
        await workloads.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).EndedUpdates.Should().BeEmpty();
        await workloads.WorkloadUpdateIntents.ExecuteUpdateAsync(
            update => update.SetProperty(intent => intent.CompletedAtUtc, DateTimeOffset.UtcNow));
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).EndedUpdates.Should().ContainSingle()
            .Which.PluginInstanceId.Should().Be(instance);

        var session = OnboardingSession.Create("session-1", Guid.NewGuid(), "matter", instance, Now);
        db.OnboardingSessions.Add(session);
        await db.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OnboardingOpen.Should().BeTrue();
        await db.OnboardingSessions.ExecuteUpdateAsync(
            update => update.SetProperty(row => row.Status, OnboardingSessionStatus.Cancelled));
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OnboardingOpen.Should().BeFalse();

        var key = Convert.ToBase64String(Enumerable.Repeat((byte)7, TrustedSigningKey.PublicKeyBytes).ToArray());
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), key, "acme", SeedIds.HostBuildTrusterId, Now, null));
        await db.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).TrustedKeys.Trusted.Should().Contain(entry => entry.PublicKeyMlDsa65 == key);
    }

    [Fact]
    public async Task Reference_state_follows_what_the_follow_ups_judge_and_nothing_else()
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflows = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var user = Guid.NewGuid();
        db.SeedUser(user);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Workflow", null, "{}", null, null, true, user, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "ext-1", "Lamp", "Light", null, DeviceAvailability.Online, Now);
        await db.SaveChangesAsync();
        await LoadedAsync<ReferenceState>(ConfigGroup.References);

        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, device.Id, "light.isOn", "{}", Now));
        var dashboard = new SharedDashboard(Guid.NewGuid(), "Hall", "{}", false, Now);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, user, Now);
        var finding = new DeviceModelFinding(Guid.NewGuid(), device.Id, "automation", automation.Id, "trigger:state",
            "device.capability.missing", "missing", FindingSeverity.Error, null, Now);
        db.Scenes.Add(scene);
        db.SharedDashboards.Add(dashboard);
        db.Automations.Add(automation);
        db.DeviceModelFindings.Add(finding);
        var added = await ChangedAsync(() => db.SaveChangesAsync());
        added.Scenes.Should().ContainSingle();
        added.SceneActions.Should().ContainSingle();
        added.Dashboards.Should().ContainSingle();
        added.Automations.Should().ContainSingle();
        added.Findings.Should().ContainSingle();

        var later = Now.AddMinutes(1);
        (await ChangedAsync(() => workflows.Workflows.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.CurrentVersionId, (Guid?)null)))).Workflows.Single().CurrentVersionId.Should().BeNull();
        (await ChangedAsync(() => workflows.Workflows.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.ExecutionTimeoutSeconds, 30)))).Workflows.Single().ExecutionTimeoutSeconds.Should().Be(30);
        (await ChangedAsync(() => workflows.Workflows.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.RetryPolicyJson, "{}")))).Workflows.Single().RetryPolicyJson.Should().Be("{}");
        (await ChangedAsync(() => workflows.Workflows.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.Name, "Renamed")))).Workflows.Single().Name.Should().Be("Renamed");
        (await ChangedAsync(() => db.Scenes.ExecuteUpdateAsync(update => update.SetProperty(row => row.Name, "Night"))))
            .Scenes.Single().Name.Should().Be("Night");
        var moved = Guid.NewGuid();
        (await ChangedAsync(() => db.SceneDeviceActions.ExecuteUpdateAsync(update => update.SetProperty(row => row.LogicalDeviceId, moved))))
            .SceneActions.Single().LogicalDeviceId.Should().Be(moved);
        (await ChangedAsync(() => db.SharedDashboards.ExecuteUpdateAsync(update => update
                .SetProperty(row => row.DefinitionJson, """{"a":1}""").SetProperty(row => row.UpdatedAtUtc, later))))
            .Dashboards.Single().UpdatedAtUtc.Should().Be(later);
        (await ChangedAsync(() => db.WritingAsync(
                ChangeSet.Of(ConfigGroup.Automations, ConfigGroup.References).With(new Change(ChangeKind.Automation, automation.Id)),
                () => db.Database.ExecuteSqlAsync(
                    $"INSERT INTO automation.automation_holds (automation_id, reason, placed_at) VALUES ({automation.Id}, {AutomationDisabledReasons.DeviceRemoved}, {later})"))))
            .Automations.Single().StoppedForRemovedDevice.Should().BeTrue();
        (await ChangedAsync(() => db.AutomationHolds.ExecuteDeleteAsync())).Automations.Single().StoppedForRemovedDevice.Should().BeFalse();
        finding.Reraise(FindingSeverity.Warning, "missing", null);
        (await ChangedAsync(() => db.SaveChangesAsync())).Findings.Single().Severity.Should().Be(FindingSeverity.Warning);
        finding.Clear(later);
        (await ChangedAsync(() => db.SaveChangesAsync())).Findings.Should().BeEmpty();
        (await ChangedAsync(() => db.SharedDashboards.ExecuteDeleteAsync())).Dashboards.Should().BeEmpty();

        saved.Taken();
        commands.Taken();
        device.Rename("Reading lamp", later);
        await db.SaveChangesAsync();
        saved.Taken().Should().NotContain(ConfigGroup.References);
        await workflows.Workflows.ExecuteUpdateAsync(update => update.SetProperty(row => row.Revision, row => row.Revision + 1));
        await db.Scenes.ExecuteUpdateAsync(update => update.SetProperty(row => row.IsEnabled, false));
        await db.LogicalDevices.ExecuteUpdateAsync(update => update.SetProperty(row => row.FriendlyName, "Desk lamp"));
        await db.Automations.ExecuteUpdateAsync(update => update.SetProperty(row => row.IsDebugMode, true));
        var written = commands.Taken();
        written.Should().NotBeEmpty();
        written.SelectMany(groups => groups).Should().NotContain(ConfigGroup.References);
    }

    private async Task<ReferenceState> ChangedAsync(Func<Task> write)
    {
        var before = await LoadedAsync<ReferenceState>(ConfigGroup.References);
        (await GroupsWrittenByAsync(write)).Should().Contain(ConfigGroup.References);
        var after = await LoadedAsync<ReferenceState>(ConfigGroup.References);
        after.Should().NotBeSameAs(before);
        return after;
    }

    private async Task<IReadOnlyList<ConfigGroup>> GroupsWrittenByAsync(Func<Task> write)
    {
        saved.Taken();
        commands.Taken();
        await write();
        return [.. saved.Taken(), .. commands.Taken().SelectMany(groups => groups)];
    }

    private static async Task<(Guid Sink, long Notification)> SeedNotificationAsync(ReeveDbContext db)
    {
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(sink);
        var user = new User(Guid.NewGuid(), "reader", "Reader", "reader@reeve.test", UserStatus.Active, false);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var notification = new UserNotificationRow { UserId = user.Id, Title = "t", Message = "m", Level = "info", CreatedAtUtc = Now };
        db.UserNotifications.Add(notification);
        await db.SaveChangesAsync();
        return (sink, notification.Id);
    }

    private static AlertDeliveryOutboxRow PendingRow(Guid sink, long notification) => new()
    {
        UserNotificationId = notification, SinkInstanceId = sink, Title = "t", Message = "m", Level = "info", State = "Pending",
        CreatedAtUtc = Now, NextAttemptAtUtc = Now, ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
    };

    private static PluginOperation Operation() => new(
        PluginOperationKind.Install, "acme.agent", Guid.NewGuid(), null, "1.0.0", Guid.NewGuid(), "replica-1", Now);

    private static AlertFingerprint Fingerprint(string feature) => AlertFingerprint.Create(
        AlertKindCatalog.All["configuration.pending"], new Dictionary<string, string?> { ["feature"] = feature });

    private Task RaiseAsync(string feature, string message = "A change waits.") => WithRegistryAsync(async registry =>
    {
        await registry.RaiseAsync(new AlertRaiseRequest(
            Fingerprint(feature), IssueSeverity.Warning,
            new AlertPayload(message, null, null, null, """{"reason":"later","code":"pending"}"""), Now));
        return true;
    });

    private async Task<bool> WithRegistryAsync(Func<EfAlertRegistry, Task<bool>> write)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await write(new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()));
    }

    private async Task<TState> LoadedAsync<TState>(ConfigGroup group) where TState : class
    {
        await services.GetServices<IConfigSnapshot>().Single(snapshot => snapshot.Group == group).ReloadAsync(CancellationToken.None);
        return services.GetRequiredService<IConfigView<TState>>().Current;
    }

    private sealed class CommandGroups : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<IReadOnlySet<ConfigGroup>> written = new();

        public IReadOnlyList<IReadOnlySet<ConfigGroup>> Taken()
        {
            var taken = new List<IReadOnlySet<ConfigGroup>>();
            while (written.TryDequeue(out var groups))
            {
                taken.Add(groups);
            }

            return taken;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            written.Enqueue(ChangeInterceptor.WrittenBy(command, eventData)?.Groups.ToHashSet() ?? []);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            written.Enqueue(ChangeInterceptor.WrittenBy(command, eventData, result)?.Groups.ToHashSet() ?? []);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SavedGroups : SaveChangesInterceptor
    {
        private readonly List<ConfigGroup> taken = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var changes = new ChangeSet();
            foreach (var entry in eventData.Context!.ChangeTracker.Entries())
            {
                ChangeCatalogue.Product.Collect(entry, changes);
            }

            taken.AddRange(changes.Groups);
            return ValueTask.FromResult(result);
        }

        public IReadOnlyList<ConfigGroup> Taken()
        {
            var result = taken.ToList();
            taken.Clear();
            return result;
        }
    }

    private sealed class RecordedGroups : IChangeChannel
    {
        private readonly Channel<ConfigGroup> published = Channel.CreateUnbounded<ConfigGroup>();
        private IChangeChannel? channel;

        public void Through(IChangeChannel real) => channel = real;

        public Task PublishAsync(ChangeSet changes, CancellationToken ct)
        {
            foreach (var group in changes.Groups)
            {
                published.Writer.TryWrite(group);
            }

            return channel?.PublishAsync(changes, ct) ?? Task.CompletedTask;
        }

        public async Task NextAsync(ConfigGroup group)
        {
            using var limit = new CancellationTokenSource(Hang);
            while (await published.Reader.ReadAsync(limit.Token) != group)
            {
            }
        }
    }

    private sealed class HeldSnapshot(ConfigGroup group, Task held) : IConfigSnapshot
    {
        private readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => asked.Task;

        public ConfigGroup Group => group;

        public ConfigSnapshotStatus Status => new(true, 0, null, null);

        public Task ReloadAsync(CancellationToken cancellationToken) => ReloadAsync(null, cancellationToken);

        public Task ReloadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken)
        {
            asked.TrySetResult();
            return held;
        }
    }
}
