using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading.Channels;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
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
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Deployments;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed class UnawaitedGroupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private readonly RecordedGroups groups = new();
    private readonly SavedGroups saved = new();
    private readonly CommandTexts commands = new();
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
            .AddSingleton<IConfigChanges>(groups)
            .AddSingleton(new WorkloadsStoreOptions())
            .AddDbContext<ReeveDbContext>((provider, options) => options.UseNpgsql(connectionString).UseTimescaleDb()
                .AddInterceptors([saved, commands, .. provider.GetServices<IInterceptor>()]))
            .AddDbContext<WorkloadsDbContext>(options => options.UseNpgsql(connectionString).AddInterceptors(commands))
            .AddConfigurationWatch()
            .AddAlertsConfigGroup()
            .AddDeploymentsConfigGroup()
            .AddDeliveriesConfigGroup()
            .AddUpkeepConfigGroup();
        services = collection.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync() => await services.DisposeAsync();

    [Fact]
    public async Task A_repeated_raise_announces_nothing_while_a_new_a_snoozed_or_a_cleared_alert_changes_the_state()
    {
        await RaiseAsync("first");
        var raised = await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts);
        saved.Taken();

        await RaiseAsync("first");

        saved.Taken().Should().BeEmpty();
        (await LoadedAsync<OpenAlertState>(ConfigGroup.Alerts)).Should().BeSameAs(raised);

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
    public async Task The_writer_of_an_alert_or_of_a_workload_row_does_not_wait_for_the_reload()
    {
        groups.Hold();

        await RaiseAsync("first").WaitAsync(Hang);
        await using var scope = services.CreateAsyncScope();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "a-module", "a-workload", Now));
        await workloads.SaveChangesAsync().WaitAsync(Hang);

        groups.Release();
    }

    [Fact]
    public async Task An_outbox_row_is_pending_until_it_is_completed_and_a_claim_or_a_retry_announces_nothing()
    {
        var sink = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.SeedPluginInstance(sink);
        var user = new User(Guid.NewGuid(), "reader", "Reader", "reader@reeve.test", UserStatus.Active, false);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeFalse();

        var notification = new UserNotificationRow { UserId = user.Id, Title = "t", Message = "m", Level = "info", CreatedAtUtc = Now };
        db.UserNotifications.Add(notification);
        await db.SaveChangesAsync();
        db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
        {
            UserNotificationId = notification.Id, SinkInstanceId = sink, Title = "t", Message = "m", Level = "info", State = "Pending",
            CreatedAtUtc = Now, NextAttemptAtUtc = Now, ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
        });
        await db.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Deliveries);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeTrue();

        var outbox = new EfAlertDeliveryOutbox(db);
        commands.Taken();
        var claimed = (await outbox.ClaimAsync([sink], [])).Single();
        await outbox.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value);
        await outbox.RescheduleAsync(claimed.Id, claimed.ClaimToken.Value, TimeSpan.Zero, new IOException("no answer"));
        commands.Taken().SelectMany(ConfigTables.For(db.Model).GroupsWrittenBy).Should().NotContain(ConfigGroup.Deliveries);

        var again = (await outbox.ClaimAsync([sink], [])).Single();
        await outbox.MarkSentAsync(again.Id, again.ClaimToken!.Value);
        await groups.NextAsync(ConfigGroup.Deliveries);
        (await LoadedAsync<DeliveryState>(ConfigGroup.Deliveries)).Pending.Should().BeFalse();
    }

    [Fact]
    public async Task Upkeep_state_follows_operations_staged_grants_ended_updates_onboarding_and_trusted_keys()
    {
        var instance = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        db.SeedPluginInstance(instance);
        var idle = await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep);
        (idle.OperationsOpen, idle.GrantsStaged, idle.OnboardingOpen, idle.EndedUpdates.Count).Should().Be((false, false, false, 0));

        var operation = new PluginOperation(
            PluginOperationKind.Install, "acme.agent", Guid.NewGuid(), null, "1.0.0", Guid.NewGuid(), "replica-1", Now);
        db.PluginOperations.Add(operation);
        await db.SaveChangesAsync();
        await groups.NextAsync(ConfigGroup.Upkeep);
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OperationsOpen.Should().BeTrue();

        var grant = new PluginGrant(Guid.NewGuid(), "acme.agent", ["http.outbound"], [], ["*"], Now, installedVersion: "1.0.0");
        grant.SetGrantsForUpdate(["http.outbound"], [], ["*"], "2.0.0", Now);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync();
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).GrantsStaged.Should().BeTrue();

        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), instance, "1.0.0", "2.0.0", DateTimeOffset.UtcNow));
        await workloads.SaveChangesAsync();
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).EndedUpdates.Should().BeEmpty();
        await workloads.WorkloadUpdateIntents.ExecuteUpdateAsync(
            update => update.SetProperty(intent => intent.CompletedAtUtc, DateTimeOffset.UtcNow));
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).EndedUpdates.Should().ContainSingle()
            .Which.PluginInstanceId.Should().Be(instance);

        var session = OnboardingSession.Create("session-1", Guid.NewGuid(), "matter", instance, Now);
        db.OnboardingSessions.Add(session);
        await db.SaveChangesAsync();
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OnboardingOpen.Should().BeTrue();
        await db.OnboardingSessions.ExecuteUpdateAsync(
            update => update.SetProperty(row => row.Status, OnboardingSessionStatus.Cancelled));
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).OnboardingOpen.Should().BeFalse();

        var key = Convert.ToBase64String(Enumerable.Repeat((byte)7, TrustedSigningKey.PublicKeyBytes).ToArray());
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), key, "acme", SeedIds.HostBuildTrusterId, Now, null));
        await db.SaveChangesAsync();
        (await LoadedAsync<UpkeepState>(ConfigGroup.Upkeep)).TrustedKeys.Trusted.Should().Contain(entry => entry.PublicKeyMlDsa65 == key);
    }

    private static AlertFingerprint Fingerprint(string feature) => AlertFingerprint.Create(
        AlertKindCatalog.All["configuration.pending"], new Dictionary<string, string?> { ["feature"] = feature });

    private Task RaiseAsync(string feature) => WithRegistryAsync(async registry =>
    {
        await registry.RaiseAsync(new AlertRaiseRequest(
            Fingerprint(feature), IssueSeverity.Warning,
            new AlertPayload("A change waits.", null, null, null, """{"reason":"later","code":"pending"}"""), Now));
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

    private sealed class CommandTexts : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> texts = new();

        public IReadOnlyList<string> Taken()
        {
            var taken = new List<string>();
            while (texts.TryDequeue(out var text))
            {
                taken.Add(text);
            }

            return taken;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SavedGroups : SaveChangesInterceptor
    {
        private readonly List<ConfigGroup> taken = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            taken.AddRange(eventData.Context!.ChangeTracker.Entries().SelectMany(ConfigTables.GroupsOf));
            return ValueTask.FromResult(result);
        }

        public IReadOnlyList<ConfigGroup> Taken()
        {
            var result = taken.ToList();
            taken.Clear();
            return result;
        }
    }

    private sealed class RecordedGroups : IConfigChanges
    {
        private readonly Channel<ConfigGroup> published = Channel.CreateUnbounded<ConfigGroup>();
        private TaskCompletionSource? held;

        public void Hold() => held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => held?.TrySetResult();

        public Task PublishAsync(ConfigGroup group, CancellationToken ct)
        {
            published.Writer.TryWrite(group);
            return held?.Task ?? Task.CompletedTask;
        }

        public async Task NextAsync(ConfigGroup group)
        {
            using var limit = new CancellationTokenSource(Hang);
            while (await published.Reader.ReadAsync(limit.Token) != group)
            {
            }
        }
    }
}
