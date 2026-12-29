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
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Deployments;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed class AlertAndDeploymentGroupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private readonly RecordedGroups groups = new();
    private readonly SavedGroups saved = new();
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
                .AddInterceptors([saved, .. provider.GetServices<IInterceptor>()]))
            .AddDbContext<WorkloadsDbContext>(options => options.UseNpgsql(connectionString))
            .AddConfigurationWatch()
            .AddAlertsConfigGroup()
            .AddDeploymentsConfigGroup();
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
