using System.Data.Common;
using System.Formats.Tar;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Pipeline;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core.Update;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginUpdateStateMachinePostgresTests : IAsyncLifetime
{
    private const string TypeId = "reeve.example.machine";
    private const string OciHost = "registry.example";
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string V1 = "1.0.0";
    private const string V2 = "1.1.0";
    private const string Deploy = "workloads.deploy";

    private static readonly Dictionary<string, (byte[] Layer, string Dll)> Artifacts = [];

    private const string Deployment = """
        {"schemaVersion":1,"workloads":[{"id":"agent","displayName":"Agent",
          "image":{"ref":"registry.example.com/acme/agent","digest":"sha256:0000000000000000000000000000000000000000000000000000000000000000"},
          "kind":"service","health":{"mode":"container"},
          "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}}]}
        """;

    private readonly string database = "update_machine_" + Guid.NewGuid().ToString("N");
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repositoryA = Guid.NewGuid();
    private readonly Guid repositoryB = Guid.NewGuid();
    private readonly List<ServiceProvider> providers = [];
    private readonly List<Guid> instanceIds = [];

    public async ValueTask InitializeAsync()
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        TestPoolRows.AddDefault(db);
        SeedRepository(db, repositoryA, "a");
        SeedRepository(db, repositoryB, "b");
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in providers)
            await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(Point.CommitSaving)]
    [InlineData(Point.CommitSaved)]
    public async Task A_crash_around_the_commit_of_an_install_without_containers_leaves_one_side_of_it(Point point)
    {
        var first = await StartAsync("replica-a", instances: 1);
        await InstallAsync(first, V1);
        first.Hooks.CrashAt(point);

        var crashed = () => InstallAsync(first, V2);
        await crashed.Should().ThrowAsync<Exception>();
        var second = await RestartAsync("replica-b");
        await SettleTwiceAsync(second);

        var committed = point == Point.CommitSaved;
        (await ReadAsync(second)).Should().Be(committed
            ? At(V2, "Done/Completed/committed/no candidate", "agent")
            : At(V1, "Failed/Interrupted/uncommitted/no candidate"));
    }

    [Fact]
    public async Task A_rollout_of_three_instances_commits_once_and_shows_the_candidate_consent_until_then()
    {
        var replica = await InstalledWithContainersAsync(3);
        replica.Script.Holding = true;

        var response = await InstallAsync(replica, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        ids.Should().HaveCount(3).And.StartWith(response.WorkloadUpdateIntentId!.Value);
        await WalkRoundsAsync(replica, ids, 2);

        (await ReadAsync(replica)).Should().Be(At(V1, "UpdatingContainers/open/uncommitted/candidate") with
        {
            Consent = $"a:{Deploy}:adapter,agent",
        });

        replica.Script.Holding = false;
        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);

        (await ReadAsync(replica)).Should().Be(Updated("Done/Completed/committed/no candidate"));
        (await AuditsAsync("plugin.permissions.granted")).Should().Be(2);
        (await OperationCountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_middle_instance_that_fails_rolls_the_whole_rollout_back()
    {
        var replica = await InstalledWithContainersAsync(3);
        await InstallAsync(replica, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        replica.Script.FailGate.Add(ids[1]);
        replica.Enforcer.ClearReceivedCalls();

        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);

        (await ReadAsync(replica)).Should().Be(At(V1, "Failed/RolledBack/uncommitted/no candidate"));
        (await OperationAsync()).Reason.Should().StartWith("3 of 3 instances:");
        await replica.Enforcer.Received().EnforceModuleAsync(TypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_rollback_that_fails_ends_as_rollback_failed_and_records_nothing()
    {
        var replica = await InstalledWithContainersAsync(1);
        await InstallAsync(replica, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        replica.Script.FailGate.Add(ids[0]);
        replica.Script.FailRollback.Add(ids[0]);

        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);

        (await ReadAsync(replica)).Should().Be(At(V1, "Failed/RollbackFailed/uncommitted/no candidate"));
    }

    [Fact]
    public async Task A_last_step_that_fails_after_the_commit_keeps_the_new_version_recorded()
    {
        var replica = await InstalledWithContainersAsync(1);
        await InstallAsync(replica, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        replica.Script.FailLast.Add(ids[0]);

        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);

        (await ReadAsync(replica)).Should().Be(Updated("Failed/LastStepFailed/committed/no candidate"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_abandoned_update_counts_as_abandoned_only_when_it_ends_uncommitted(bool commits)
    {
        var replica = await InstalledWithContainersAsync(1);
        replica.Script.Holding = true;
        await InstallAsync(replica, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await WalkRoundsAsync(replica, ids, 1);

        await using (var scope = replica.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginOperations>().RequestAbandonAsync(ids[0], Token);
            if (!commits)
                await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateAbandonService>().AbandonAsync(ids[0], actorId, Token);
        }

        replica.Script.Holding = false;
        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);

        (await ReadAsync(replica)).Should().Be(commits
            ? Updated("Done/Completed/committed/no candidate")
            : At(V1, "Failed/Abandoned/uncommitted/no candidate"));
    }

    [Fact]
    public async Task A_crash_before_any_intent_exists_ends_as_interrupted_with_the_old_state()
    {
        var first = await InstalledWithContainersAsync(1);
        first.Hooks.CrashAt(Point.RolloutSaved);

        var crashed = () => InstallAsync(first, V2);
        await crashed.Should().ThrowAsync<Exception>();
        var second = await RestartAsync("replica-b");
        await SettleTwiceAsync(second);

        (await ReadAsync(second)).Should().Be(At(V1, "Failed/Interrupted/uncommitted/no candidate"));
    }

    [Fact]
    public async Task A_crash_after_the_intents_and_before_the_response_still_completes()
    {
        var first = await InstalledWithContainersAsync(1);
        first.Hooks.CrashAfterIntents = true;

        var crashed = () => InstallAsync(first, V2);
        await crashed.Should().ThrowAsync<Exception>();
        var second = await RestartAsync("replica-b");
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await SettleTwiceAsync(second);
        (await OperationAsync()).FinishedUtc.Should().BeNull();
        await WalkToEndAsync(second, ids);
        await SettleTwiceAsync(second);

        (await ReadAsync(second)).Should().Be(Updated("Done/Completed/committed/no candidate"));
    }

    [Theory]
    [InlineData(Point.CommitSaving)]
    [InlineData(Point.CommitSaved)]
    public async Task A_crash_inside_the_commit_stage_commits_exactly_once(Point point)
    {
        var first = await InstalledWithContainersAsync(1);
        await InstallAsync(first, V2);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        first.Hooks.CrashAt(point);

        var crashed = () => WalkToEndAsync(first, ids, first.Hooks.Token);
        await crashed.Should().ThrowAsync<OperationCanceledException>();
        var second = await RestartAsync("replica-b");
        await WalkToEndAsync(second, ids);
        await SettleTwiceAsync(second);

        (await ReadAsync(second)).Should().Be(Updated("Done/Completed/committed/no candidate"));
        (await AuditsAsync("plugin.permissions.granted")).Should().Be(point == Point.CommitSaving ? 2 : 1);
    }

    [Fact]
    public async Task An_auto_update_that_completes_is_booked_once()
    {
        var replica = await SubscribedAsync();

        await PassAsync(replica);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);
        await SettleTwiceAsync(replica);
        await PassAsync(replica);

        (await ReadAsync(replica)).Should().Be(Updated("Done/Completed/committed/no candidate") with
        {
            Subscription = "1.1.0/0/none",
        });
        (await AuditsAsync("plugin.autoupdate.applied")).Should().Be(1);
        (await OperationCountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task An_auto_update_that_rolls_back_is_tried_up_to_the_budget_and_then_parked()
    {
        var replica = await SubscribedAsync();

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await PassAsync(replica);
            var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
            replica.Script.FailGate.Add(ids[0]);
            await WalkToEndAsync(replica, ids);
            await SettleTwiceAsync(replica);
        }

        await PassAsync(replica);

        (await ReadAsync(replica)).Should().Be(At(V1, "Failed/RolledBack/uncommitted/no candidate") with
        {
            Subscription = "1.0.0/2/1.1.0",
        });
        (await OperationCountAsync()).Should().Be(3);
        (await AuditsAsync("plugin.autoupdate.blocked")).Should().Be(1);
    }

    [Fact]
    public async Task An_abandoned_auto_update_declines_the_version()
    {
        var replica = await SubscribedAsync();
        replica.Script.Holding = true;
        await PassAsync(replica);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await WalkRoundsAsync(replica, ids, 1);
        await using (var scope = replica.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginOperations>().RequestAbandonAsync(ids[0], Token);
            await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateAbandonService>().AbandonAsync(ids[0], actorId, Token);
        }

        replica.Script.Holding = false;
        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);
        await PassAsync(replica);

        (await ReadAsync(replica)).Should().Be(At(V1, "Failed/Abandoned/uncommitted/no candidate") with
        {
            Subscription = "1.1.0/0/none",
        });
        (await OperationCountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_crash_between_the_commit_and_the_booking_books_the_auto_update_once()
    {
        var first = await SubscribedAsync();
        await PassAsync(first);
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await WalkToEndAsync(first, ids);
        first.Hooks.CrashAt(Point.CloseSaving);
        await first.Services.GetRequiredService<PluginUpkeepOperations>().SettleAsync(Token);
        (await OperationAsync()).FinishedUtc.Should().BeNull();
        (await AuditsAsync("plugin.autoupdate.applied")).Should().Be(0);

        var second = await RestartAsync("replica-b");
        await SettleTwiceAsync(second);
        await SettleTwiceAsync(second);

        (await ReadAsync(second)).Should().Be(Updated("Done/Completed/committed/no candidate") with
        {
            Subscription = "1.1.0/0/none",
        });
        (await AuditsAsync("plugin.autoupdate.applied")).Should().Be(1);
    }

    [Fact]
    public async Task A_type_without_containers_switches_its_repository_in_one_row()
    {
        var replica = await StartAsync("replica-a", instances: 1);
        await InstallAsync(replica, V1);

        await InstallAsync(replica, V2, repositoryB);

        (await ReadAsync(replica)).Should().Be(new Durable(
            $"b/{V2}/Unsigned/b{V2}", $"b:{Deploy}:agent", "Done/Completed/committed/no candidate", "none", $"b:{Deploy}:agent"));
    }

    [Fact]
    public async Task A_type_with_containers_refuses_another_repository_and_changes_nothing()
    {
        var replica = await InstalledWithContainersAsync(1);

        var refused = () => InstallAsync(replica, V2, repositoryB);

        (await refused.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.ContainerSourceDiffersReason);
        (await ReadAsync(replica)).Should().Be(At(V1, "Failed/Failed/uncommitted/no candidate"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_and_a_close_that_race_leave_exactly_one_winner(bool closeWins)
    {
        var replica = await InstalledWithContainersAsync(1);
        var other = await RestartAsync("replica-b", keep: replica.Script);
        await InstallAsync(replica, V2);
        var operation = await OperationAsync();
        var ids = operation.WorkloadUpdateIntentIds;
        Task<bool> CloseAsync() => other.Services.GetRequiredService<IPluginOperations>()
            .ConcludeAsync(operation, PluginOperationOutcome.Interrupted, "interrupted", "Closed by the test.", Token);

        if (closeWins)
        {
            var closed = false;
            replica.Hooks.Before(Point.CommitSaving, async () => closed = await CloseAsync());
            var commit = () => WalkToEndAsync(replica, ids);
            await commit.Should().ThrowAsync<DbUpdateConcurrencyException>();
            await WalkToEndAsync(replica, ids);

            closed.Should().BeTrue();
            (await ReadAsync(replica)).Should().Be(At(V1, "Failed/Interrupted/uncommitted/no candidate"));
        }
        else
        {
            other.Hooks.Before(Point.CloseSaving, () => WalkToEndAsync(replica, ids));
            var close = CloseAsync;

            await close.Should().ThrowAsync<PluginOperationEndedException>();
            await SettleTwiceAsync(replica);
            (await ReadAsync(replica)).Should().Be(Updated("Done/Completed/committed/no candidate"));
        }
    }

    [Fact]
    public async Task A_permission_edit_that_races_the_rollout_is_refused_and_never_lost()
    {
        var replica = await InstalledWithContainersAsync(1);
        Task? racing = null;
        Task EditAsync() => Task.Run(async () =>
        {
            await using var scope = replica.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPluginPermissionsService>()
                .UpdatePermissionsAsync(actorId, TypeId, new UpdatePluginPermissionsRequest([], [], []), cancellationToken: Token);
        }, Token);
        replica.Hooks.Before(Point.RolloutSaving, async () =>
        {
            racing = EditAsync();
            await AdvisoryLockHolder.WaitForWaiterAsync(
                TestDbContextFactory.ConnectionStringForTestDatabase(database), racing);
        });

        await InstallAsync(replica, V2);

        await ((Func<Task>)(() => racing!)).Should().ThrowAsync<PluginUpdateInProgressException>();
        (await ReadAsync(replica)).Grants.Should().Be(At(V1, "unused").Grants);
        await ((Func<Task>)EditAsync).Should().ThrowAsync<PluginUpdateInProgressException>();
        var ids = (await OperationAsync()).WorkloadUpdateIntentIds;
        await WalkToEndAsync(replica, ids);
        await SettleTwiceAsync(replica);
        (await ReadAsync(replica)).Should().Be(Updated("Done/Completed/committed/no candidate"));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Durable(string Installation, string Grants, string Operation, string Subscription, string Consent);

    private static Durable At(string version, string operation, string consent = "agent")
    {
        return new Durable(
            $"a/{version}/Unsigned/a{version}", $"a:{Deploy}:{consent}", operation, "none", $"a:{Deploy}:{consent}");
    }

    private static Durable Updated(string operation) => At(V2, operation, "adapter,agent");

    private async Task<Durable> ReadAsync(Replica replica)
    {
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        var installation = await db.PluginInstallations.AsNoTracking().SingleAsync(Token);
        var grants = await db.PluginGrants.AsNoTracking().ToListAsync(Token);
        var operation = await OperationAsync();
        var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleOrDefaultAsync(Token);
        await using var scope = replica.Services.CreateAsyncScope();
        var effective = await scope.ServiceProvider.GetRequiredService<IDeploymentConsentStore>()
            .GetEffectiveGrantAsync(TypeId, Token);
        return new Durable(
            $"{Label(installation.RepositoryId)}/{installation.InstalledVersion}/{installation.SignatureStatus}/{ReleaseOf(installation.ArtifactSha256)}",
            string.Join(";", grants.Select(Describe)),
            $"{operation.Phase}/{operation.Outcome?.ToString() ?? "open"}/"
                + $"{(operation.CommittedUtc is null ? "uncommitted" : "committed")}/{(operation.Candidate is null ? "no candidate" : "candidate")}",
            subscription is null
                ? "none"
                : $"{subscription.BaselineVersion}/{subscription.AutoUpdateAttempts}/{subscription.PendingApprovalVersion ?? "none"}",
            effective is null ? "none" : Describe(effective));
    }

    private string Label(Guid repositoryId) => repositoryId == repositoryA ? "a" : "b";

    private string Describe(PluginGrant grant) =>
        $"{Label(grant.RepositoryId)}:{string.Join(",", grant.GrantedCodes())}:"
        + string.Join(",", (grant.ConsentedProfile?.Workloads.Keys ?? []).Order(StringComparer.Ordinal));

    private static string ReleaseOf(string? sha) =>
        Artifacts.Single(pair => Hex(pair.Value.Layer) == sha).Key;

    private async Task<PluginOperation> OperationAsync()
    {
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        return await db.PluginOperations.AsNoTracking().OrderByDescending(row => row.StartedUtc).FirstAsync(Token);
    }

    private async Task<int> OperationCountAsync()
    {
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        return await db.PluginOperations.CountAsync(Token);
    }

    private async Task<int> AuditsAsync(string action)
    {
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        return await db.AuditEntries.CountAsync(entry => entry.EventType == action, Token);
    }

    private async Task<Replica> StartAsync(string replicaId, int instances)
    {
        await using (var db = TestDbContextFactory.Create(database, ensureFresh: false))
        {
            for (var index = 0; index < instances; index++)
            {
                var instance = new PluginInstance(Guid.NewGuid(), TypeId, "Machine " + index, false, DateTimeOffset.UtcNow.AddSeconds(index));
                db.PluginInstances.Add(instance);
                instanceIds.Add(instance.Id);
            }

            await db.SaveChangesAsync();
        }

        var replica = Build(replicaId, new Script());
        await using var scope = replica.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadsSchemaMigrator>().MigrateAsync();
        await LoadSettingsAsync(replica);
        return replica;
    }

    private async Task<Replica> RestartAsync(string replicaId, Script? keep = null)
    {
        var replica = Build(replicaId, keep ?? new Script());
        await LoadSettingsAsync(replica);
        return replica;
    }

    private static Task LoadSettingsAsync(Replica replica) =>
        replica.Services.GetServices<IConfigSnapshot>()
            .Single(snapshot => snapshot.Group == ConfigGroup.Workloads)
            .ReloadAsync(CancellationToken.None);

    private async Task<Replica> InstalledWithContainersAsync(int instances)
    {
        var replica = await StartAsync("replica-a", instances);
        await InstallAsync(replica, V1);
        await using var scope = replica.Services.CreateAsyncScope();
        var now = DateTimeOffset.UtcNow;
        (await scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>()
            .TryAddAsync(WorkloadGroup.Record(TypeId, repositoryA.ToString("D"), V1, now))).Should().BeTrue();
        foreach (var instanceId in instanceIds)
        {
            await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
                .AddAsync(WorkloadInstance.Create(Guid.NewGuid(), instanceId, TypeId, "adapter", now));
        }

        return replica;
    }

    private async Task<Replica> SubscribedAsync()
    {
        var replica = await InstalledWithContainersAsync(1);
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        var role = await db.Roles.FirstAsync(row => row.IsSystem, Token);
        var user = new User(actorId, "machine-admin", "Machine admin", null, UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, role.Id, DateTimeOffset.UtcNow));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), TypeId, repositoryA, V1, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        return replica;
    }

    private async Task PassAsync(Replica replica)
    {
        await using var scope = replica.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PluginRepositoryService>()
            .ProcessAutoUpdateSubscriptionsAsync(repositoryA, Token);
    }

    private async Task<InstallPluginFromRepositoryResponse> InstallAsync(Replica replica, string version, Guid? repositoryId = null)
    {
        await using var scope = replica.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PluginRepositoryService>().InstallAsync(
            actorId, repositoryId ?? repositoryA,
            new InstallPluginFromRepositoryRequest(
                version, "Machine", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install", "source_repository_changed"],
                WorkloadConsentAcknowledged: true,
                InstanceId: instanceIds[0]),
            cancellationToken: Token);
    }

    private static async Task SettleTwiceAsync(Replica replica)
    {
        var upkeep = replica.Services.GetRequiredService<PluginUpkeepOperations>();
        await upkeep.SettleAsync(Token);
        await upkeep.SettleAsync(Token);
    }

    private static async Task WalkRoundsAsync(
        Replica replica, IReadOnlyList<Guid> intentIds, int rounds, CancellationToken cancellationToken = default)
    {
        var orchestratorType = typeof(GroupManifestUpdatePlanner).Assembly
            .GetType("Reeve.Workloads.Core.Update.WorkloadUpdateOrchestrator", throwOnError: true)!;
        var walk = orchestratorType.GetMethod("WalkAsync")!;
        for (var round = 0; round < rounds; round++)
        {
            foreach (var intentId in intentIds)
            {
                await using var scope = replica.Services.CreateAsyncScope();
                var intent = await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateIntentRepository>()
                    .GetByIdAsync(intentId);
                if (intent!.IsTerminal)
                    continue;

                await (Task)walk.Invoke(scope.ServiceProvider.GetRequiredService(orchestratorType), [intent, cancellationToken])!;
            }
        }
    }

    private static async Task WalkToEndAsync(
        Replica replica, IReadOnlyList<Guid> intentIds, CancellationToken cancellationToken = default)
    {
        await WalkRoundsAsync(replica, intentIds, 10, cancellationToken);
        await using var scope = replica.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IWorkloadUpdateIntentRepository>();
        foreach (var intentId in intentIds)
            (await repository.GetByIdAsync(intentId))!.IsTerminal.Should().BeTrue();
    }

    private Replica Build(string replicaId, Script script)
    {
        var hooks = new Hooks();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = TestDbContextFactory.ConnectionStringForTestDatabase(database),
            ["REPLICA_ID"] = replicaId,
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Plugins:AutoUpdateMaxAttempts"] = "2",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterServices(configuration);

        services.AddSingleton<IInterceptor>(hooks);
        Replace<IWorkloadGroupManifestSource>(services, new NoWorkloadsAtEveryVersion());

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove]));
        Replace(services, authorization);

        var oci = Substitute.For<IOciArtifactClient>();
        oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Artifacts.Values
                .Single(artifact => call.ArgAt<string>(1).Contains(Hex(artifact.Layer), StringComparison.OrdinalIgnoreCase)).Layer));
        Replace(services, oci);
        services.Configure<RepositoryHostPolicyOptions>(options => options.AllowedHosts = [OciHost]);
        Replace<IPluginArtifactStore>(services, new Reeve.Plugins.Testing.TestPluginArtifactStore());
        Replace<IPooledTypeVerification>(services, new AcceptingPool());
        Replace<IBackendReplicas>(services, new FakeBackendReplicas(replicaId, DateTimeOffset.UtcNow.AddMinutes(-1)));
        Replace(services, Substitute.For<IClusterBus>());
        Replace(services, Substitute.For<IPluginInstanceManager>());
        var enforcer = Substitute.For<IWorkloadConsentEnforcer>();
        Replace(services, enforcer);
        Replace<IConfigView<UpkeepState>>(services, new ComputedConfigView<UpkeepState>(() => UpkeepStates.Of(operationsOpen: true)));

        Decorate<IWorkloadRequirementsService>(services, inner => new NewPrivilegeRequirements(inner));
        Decorate<IWorkloadUpdateInitiator>(services, inner => new CrashingInitiator(inner, hooks));

        ScriptStages(services, script);
        services.AddSingleton<IStage<WorkloadUpdateStageContext>>(new LastStage(script));

        var provider = services.BuildServiceProvider();
        providers.Add(provider);
        return new Replica(provider, hooks, script, enforcer);
    }

    private static void ScriptStages(IServiceCollection services, Script script)
    {
        foreach (var descriptor in services
                     .Where(candidate => candidate.ServiceType == typeof(IStage<WorkloadUpdateStageContext>)
                         && candidate.ImplementationType?.Assembly == typeof(GroupManifestUpdatePlanner).Assembly)
                     .ToList())
        {
            services.Remove(descriptor);
            services.AddScoped<IStage<WorkloadUpdateStageContext>>(provider => new ScriptedStage(
                (IStage<WorkloadUpdateStageContext>)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!),
                script));
        }
    }

    private static void Replace<T>(IServiceCollection services, T instance) where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    private static void Decorate<T>(IServiceCollection services, Func<T, T> wrap) where T : class
    {
        var descriptor = services.Last(candidate => candidate.ServiceType == typeof(T));
        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(
            typeof(T),
            provider => wrap((T)(descriptor.ImplementationInstance
                ?? descriptor.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!))),
            descriptor.Lifetime));
    }

    private void SeedRepository(ReeveDbContext db, Guid repositoryId, string label)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"{OciHost}/{label}", label, null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        foreach (var version in (string[])[V1, V2])
        {
            var (layer, dll) = Artifact(label, version);
            var framework = $"net{Reeve.Application.Versioning.HostRuntimeVersion.Current.Major}.0";
            var manifest = $$"""
            {"pluginTypeId":"{{TypeId}}","version":"{{version}}","displayName":"Machine","dllAssetName":"{{Entry}}",
             "declared":{{PluginFixtureEntry.DeclaredSection}},
             "builds":[{"targetFramework":"{{framework}}","sha256":"{{dll}}","minSdkVersion":"1.4.0"}],
             "permissions":["{{Deploy}}"],
             "deployment":{{Deployment}}}
            """;
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, version, DateTimeOffset.UnixEpoch, manifest,
                $"{OciHost}/{label}:{version}", Hex(layer), false, DateTimeOffset.UnixEpoch));
        }
    }

    private static (byte[] Layer, string Dll) Artifact(string label, string version)
    {
        var key = label + version;
        lock (Artifacts)
        {
            if (!Artifacts.TryGetValue(key, out var artifact))
            {
                var major = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
                var dll = Assembly("Machine" + key, major);
                using var output = new MemoryStream();
                using (var writer = new TarWriter(output, leaveOpen: true))
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"net{major}.0/{Entry}") { DataStream = new MemoryStream(dll) });
                Artifacts[key] = artifact = (output.ToArray(), Hex(dll));
            }

            return artifact;
        }
    }

    private static byte[] Assembly(string name, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record Replica(ServiceProvider Services, Hooks Hooks, Script Script, IWorkloadConsentEnforcer Enforcer);

    public enum Point
    {
        RolloutSaving,
        RolloutSaved,
        CommitSaving,
        CommitSaved,
        CloseSaving,
    }

    private sealed class Hooks : ISaveChangesInterceptor, IDbTransactionInterceptor, IDbConnectionInterceptor
    {
        private readonly CancellationTokenSource crash = new();
        private readonly Dictionary<Point, Func<Task>> actions = [];
        private Point? saved;

        public CancellationToken Token => crash.Token;

        public bool CrashAfterIntents { get; set; }

        public void Before(Point point, Func<Task> action) => actions[point] = action;

        public void CrashAt(Point point) => actions[point] = () =>
        {
            Kill();
            return Task.CompletedTask;
        };

        public void Kill()
        {
            crash.Cancel();
            throw new OperationCanceledException(crash.Token);
        }

        public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<PluginOperation>())
            {
                if (entry.State != EntityState.Modified)
                    continue;

                if (Turned(entry.Property(row => row.CommittedUtc)))
                    await ReachAsync(Point.CommitSaving, Point.CommitSaved);
                else if (Turned(entry.Property(row => row.FinishedUtc)))
                    await ReachAsync(Point.CloseSaving, null);
                else if (entry.Property(row => row.Candidate).IsModified && entry.Entity.Candidate is not null)
                    await ReachAsync(Point.RolloutSaving, Point.RolloutSaved);
            }

            return result;
        }

        public Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            var point = saved;
            saved = null;
            return point is { } reached ? RunAsync(reached) : Task.CompletedTask;
        }

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return ValueTask.FromResult(result);
        }

        private static bool Turned(Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry property) =>
            property is { IsModified: true, OriginalValue: null, CurrentValue: not null };

        private async Task ReachAsync(Point saving, Point? after)
        {
            saved = after;
            await RunAsync(saving);
        }

        private Task RunAsync(Point point) => actions.Remove(point, out var action) ? action() : Task.CompletedTask;

        private void ThrowIfCrashed()
        {
            if (crash.IsCancellationRequested)
                throw new OperationCanceledException(crash.Token);
        }
    }

    private sealed class CrashingInitiator(IWorkloadUpdateInitiator inner, Hooks hooks)
        : IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator
    {
        public async Task<WorkloadUpdateInitiationResult> InitiateAsync(
            WorkloadUpdateInitiationRequest request, CancellationToken cancellationToken = default)
        {
            var result = await inner.InitiateAsync(request, cancellationToken);
            if (hooks.CrashAfterIntents)
                hooks.Kill();
            return result;
        }

        public Task<WorkloadUpdateCohortInitiationResult> InitiateCohortAsync(
            WorkloadUpdateCohortInitiationRequest request, CancellationToken cancellationToken = default) =>
            ((IWorkloadUpdateCohortInitiator)inner).InitiateCohortAsync(request, cancellationToken);
    }

    private sealed class NewPrivilegeRequirements(IWorkloadRequirementsService inner) : IWorkloadRequirementsService
    {
        public Task<WorkloadRequirementsResult> ForInstallAsync(
            WorkloadInstallRequirementsQuery query, CancellationToken cancellationToken = default) =>
            inner.ForInstallAsync(query, cancellationToken);

        public Task<WorkloadRequirementsResult> ForParameterEditAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> newValues, CancellationToken cancellationToken = default) =>
            inner.ForParameterEditAsync(workloadInstanceId, newValues, cancellationToken);

        public async Task<WorkloadRequirementsResult> ForUpdateAsync(
            Guid groupInstanceId, string targetVersion, IReadOnlyDictionary<string, string?>? operatorParameters = null,
            IReadOnlyCollection<string>? adoptDeclaredResourceWorkloadIds = null, CancellationToken cancellationToken = default)
        {
            var result = await inner.ForUpdateAsync(
                groupInstanceId, targetVersion, operatorParameters, adoptDeclaredResourceWorkloadIds, cancellationToken);
            return result.Read is not { } read
                ? result
                : WorkloadRequirementsResult.Found(read with
                {
                    After = new Dictionary<string, WorkloadPrivilegeRequirements>
                    {
                        ["adapter"] = new() { Kind = WorkloadKind.Service },
                    },
                });
        }
    }

    private sealed class Script
    {
        public bool Holding { get; set; }

        public HashSet<Guid> FailGate { get; } = [];

        public HashSet<Guid> FailRollback { get; } = [];

        public HashSet<Guid> FailLast { get; } = [];
    }

    private sealed class ScriptedStage(IStage<WorkloadUpdateStageContext> inner, Script script)
        : IStage<WorkloadUpdateStageContext>
    {
        public string Id => inner.Id;

        public StagePlacement Placement => inner.Placement;

        public StageReversibility Reversibility => inner.Reversibility;

        public StageBudget Budget => inner.Budget;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken) =>
            inner.Id != WorkloadUpdateStages.HealthGate ? inner.UpAsync(context, cancellationToken)
            : script.FailGate.Contains(context.IntentId) ? ValueTask.FromResult(StageOutcome.Failed("the gate refused"))
            : script.Holding ? ValueTask.FromResult(StageOutcome.Working("held by the test"))
            : inner.UpAsync(context, cancellationToken);

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken) =>
            inner.Id == WorkloadUpdateStages.Params && script.FailRollback.Contains(context.IntentId)
                ? ValueTask.FromResult(StageOutcome.Failed("the rollback refused"))
                : inner.DownAsync(context, cancellationToken);
    }

    private sealed class LastStage(Script script) : IStage<WorkloadUpdateStageContext>
    {
        public string Id => "stage.test.last";

        public StagePlacement Placement => StagePlacement.After(PluginVersionCommitStage.StageId);

        public StageReversibility Reversibility => StageReversibility.Reversible;

        public StageBudget Budget => StageBudget.None;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(script.FailLast.Contains(context.IntentId)
                ? StageOutcome.Failed("the last step refused")
                : StageOutcome.Done);

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(StageOutcome.Done);
    }

    private sealed class AcceptingPool : IPooledTypeVerification
    {
        public event Action<PooledTypeRefusal>? Refused
        {
            add { }
            remove { }
        }

        public Task EnsureAsync(string poolId, PooledTypeSource source, CancellationToken cancellationToken) => Task.CompletedTask;

        public void Forget(string pluginTypeId)
        {
        }
    }

    private sealed class NoWorkloadsAtEveryVersion : IWorkloadGroupManifestSource
    {
        public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult(AvailableGroupManifestRead.Nothing);

        public Task<GroupManifestRead> GetAtVersionAsync(
            string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
            => Task.FromResult(new GroupManifestRead(new DeploymentManifest { SchemaVersion = 1, Workloads = [] }, Refused: false));
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}
