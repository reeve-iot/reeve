using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class OnePluginUpdateRecordMigrationTests
{
    private const string BeforeMigration = "20270101101214_StoreMeterHours";

    private const string Type = "matter";

    private const string From = "1.0.0";

    private const string To = "1.1.0";

    private static readonly DateTimeOffset Installed = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Started = Installed.AddDays(1);

    private static readonly string[] PriorCodes = [DeploymentGrantPrecedence.DeployCode];

    private static readonly string[] StagedCodes = [DeploymentGrantPrecedence.DeployCode, "http.outbound"];

    private readonly Guid repositoryId = Guid.NewGuid();

    private readonly Guid actorId = Guid.NewGuid();

    [Fact]
    public async Task A_walking_update_becomes_a_candidate_the_commit_stage_records()
    {
        var database = nameof(A_walking_update_becomes_a_candidate_the_commit_stage_records);
        await using var db = await PreviousAsync(database, withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var clicked = Member(workloads, Started.AddSeconds(-30));
        var sibling = Member(workloads, Started.AddSeconds(2));
        var earlier = Member(workloads, Started.AddDays(-1));
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StagedUpdateAsync(db, clicked);

        await MigrateAsync(db);

        var operation = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.WorkloadUpdateIntentIds.Should().Equal(clicked, sibling);
        operation.WorkloadUpdateIntentIds.Should().NotContain(earlier);
        operation.CommittedUtc.Should().BeNull();
        operation.Candidate.Should().NotBeNull();
        operation.Candidate!.Version.Should().Be(To);
        operation.Candidate.SignatureStatus.Should().Be(SignatureStatus.Verified);
        operation.Candidate.VerifyingPublicKey.Should().Be("key-b");
        operation.Candidate.GrantedCodes.Should().BeEquivalentTo(StagedCodes);
        operation.Candidate.GrantedHosts.Should().Equal("api.example.com");
        operation.Candidate.GrantedDeviceTypes.Should().BeEmpty();
        Networks(ConsentColumnJson.DeserializeProfile(operation.Candidate.ConsentJson)).Should().Equal("iot", "lan");
        var prior = await GrantAsync(db);
        prior.GrantedCodes().Should().Equal(PriorCodes);
        Networks(prior.ConsentedProfile).Should().Equal("lan");

        await CommitAsync(database, clicked);

        db.ChangeTracker.Clear();
        var installation = await db.PluginInstallations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        installation.InstalledVersion.Should().Be(To);
        installation.SignatureStatus.Should().Be(SignatureStatus.Verified);
        installation.VerifyingPublicKeyMlDsa65.Should().Be("key-b");
        installation.ArtifactSha256.Should().Be(new string('b', 64));
        var committed = await GrantAsync(db);
        committed.GrantedCodes().Should().BeEquivalentTo(StagedCodes);
        committed.InstalledVersion.Should().Be(To);
        Networks(committed.ConsentedProfile).Should().Equal("iot", "lan");
    }

    [Fact]
    public async Task A_converted_update_that_rolls_back_leaves_the_prior_grant_and_is_booked_as_one_attempt()
    {
        var database = nameof(A_converted_update_that_rolls_back_leaves_the_prior_grant_and_is_booked_as_one_attempt);
        await using var db = await PreviousAsync(database, withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var intent = Member(workloads, Started);
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StagedUpdateAsync(db, intent);
        await SubscriptionAsync(db, attempts: 2);

        await MigrateAsync(db);

        (await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .IsSubscriptionAttempt.Should().BeTrue();
        (await SubscriptionAsync(db)).AutoUpdateAttempts.Should().Be(1);

        await EndIntentAsync(db, intent, "RolledBack", "health gate timed out");
        await UpkeepAsync(database, db);

        var operation = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        operation.Outcome.Should().Be(PluginOperationOutcome.RolledBack);
        operation.Candidate.Should().BeNull();
        (await GrantAsync(db)).GrantedCodes().Should().Equal(PriorCodes);
        (await SubscriptionAsync(db)).AutoUpdateAttempts.Should().Be(2);
    }

    [Fact]
    public async Task An_abandoned_walk_is_still_abandoned_after_the_migration()
    {
        var database = nameof(An_abandoned_walk_is_still_abandoned_after_the_migration);
        await using var db = await PreviousAsync(database, withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var intent = Member(workloads, Started);
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StagedUpdateAsync(db, intent);
        await EndIntentAsync(db, intent, "RolledBack", "Update abandoned by operator (user unknown) from phase Deploying.");

        await MigrateAsync(db);
        await UpkeepAsync(database, db);

        (await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .Outcome.Should().Be(PluginOperationOutcome.Abandoned);
    }

    [Theory]
    [InlineData("UpdatingContainers")]
    [InlineData("CheckingInPool")]
    public async Task An_update_that_never_started_its_containers_gets_the_prior_grant_back_and_no_candidate(string phase)
    {
        await using var db = await PreviousAsync($"never_started_{phase}", withWorkloads: true);
        await StagedUpdateAsync(db, recorded: null, phase);

        await MigrateAsync(db);

        var operation = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        operation.WorkloadUpdateIntentIds.Should().BeEmpty();
        operation.Candidate.Should().BeNull();
        operation.CommittedUtc.Should().BeNull();
        var grant = await GrantAsync(db);
        grant.GrantedCodes().Should().Equal(PriorCodes);
        Networks(grant.ConsentedProfile).Should().Equal("lan");
    }

    [Fact]
    public async Task An_update_whose_version_is_already_installed_is_committed_and_keeps_its_grant()
    {
        var database = nameof(An_update_whose_version_is_already_installed_is_committed_and_keeps_its_grant);
        await using var db = await PreviousAsync(database, withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var intent = Member(workloads, Started);
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StagedUpdateAsync(db, intent, installedVersion: To);
        await EndIntentAsync(db, intent, "Completed", null);

        await MigrateAsync(db);

        var operation = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        operation.CommittedUtc.Should().NotBeNull();
        operation.Candidate.Should().BeNull();
        operation.WorkloadUpdateIntentIds.Should().Equal(intent);
        (await GrantAsync(db)).GrantedCodes().Should().BeEquivalentTo(StagedCodes);

        await UpkeepAsync(database, db);

        (await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .Outcome.Should().Be(PluginOperationOutcome.Completed);
    }

    [Fact]
    public async Task An_update_without_its_release_row_gets_no_candidate_and_the_commit_stage_refuses_it()
    {
        var database = nameof(An_update_without_its_release_row_gets_no_candidate_and_the_commit_stage_refuses_it);
        await using var db = await PreviousAsync(database, withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var intent = Member(workloads, Started);
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StagedUpdateAsync(db, intent, withRelease: false);

        await MigrateAsync(db);
        var outcome = await CommitAsync(database, intent);

        outcome.Should().NotBe(Reeve.Pipeline.StageOutcome.Done);
        db.ChangeTracker.Clear();
        (await db.PluginInstallations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .InstalledVersion.Should().Be(From);
        (await GrantAsync(db)).GrantedCodes().Should().Equal(PriorCodes);
    }

    [Fact]
    public async Task A_switch_of_repository_under_containers_gets_no_candidate_and_its_fresh_grant_goes()
    {
        await using var db = await PreviousAsync(
            nameof(A_switch_of_repository_under_containers_gets_no_candidate_and_its_fresh_grant_goes), withWorkloads: true);
        var workloads = WorkloadsTestContext.Unmigrated(db);
        var intent = Member(workloads, Started);
        workloads.WorkloadGroups.Add(WorkloadGroup.Record(Type, repositoryId.ToString("D"), From, Installed));
        await workloads.SaveChangesAsync(TestContext.Current.CancellationToken);
        var target = Guid.NewGuid();
        Repository(db, repositoryId);
        Repository(db, target);
        db.PluginRepositoryReleases.Add(Release(target));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, Type, From, actorId, Installed));
        db.PluginGrants.Add(new PluginGrant(repositoryId, Type, PriorCodes, [], [], Installed, From));
        db.PluginGrants.Add(new PluginGrant(target, Type, StagedCodes, [], [], Started));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await OperationAsync(db, target, "UpdatingContainers", intent);

        await MigrateAsync(db);

        (await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .Candidate.Should().BeNull();
        (await GrantAsync(db)).RepositoryId.Should().Be(repositoryId);
    }

    [Theory]
    [InlineData(false, From, false)]
    [InlineData(true, From, true)]
    [InlineData(false, To, true)]
    public async Task A_staged_grant_with_no_open_operation_is_settled_as_the_old_upkeep_would(
        bool editedAfterStaging, string installedVersion, bool keeps)
    {
        await using var db = await PreviousAsync($"settle_{editedAfterStaging}_{installedVersion}", withWorkloads: true);
        string[] stored = editedAfterStaging ? [.. StagedCodes, "devices.read"] : StagedCodes;
        await StagedGrantAsync(db, stored, installedVersion);

        await MigrateAsync(db);

        (await GrantAsync(db)).GrantedCodes().Should().BeEquivalentTo(keeps ? stored : PriorCodes);
    }

    [Fact]
    public async Task An_attempt_with_no_open_operation_keeps_its_count()
    {
        await using var db = await PreviousAsync(nameof(An_attempt_with_no_open_operation_keeps_its_count), withWorkloads: true);
        Repository(db, repositoryId);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await SubscriptionAsync(db, attempts: 2);

        await MigrateAsync(db);

        (await SubscriptionAsync(db)).AutoUpdateAttempts.Should().Be(2);
    }

    [Fact]
    public async Task A_database_without_the_workload_tables_is_converted()
    {
        await using var db = await PreviousAsync(
            nameof(A_database_without_the_workload_tables_is_converted), withWorkloads: false);
        await StagedUpdateAsync(db, Guid.NewGuid());

        await MigrateAsync(db);

        var operation = await db.PluginOperations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        operation.WorkloadUpdateIntentIds.Should().BeEmpty();
        operation.Candidate.Should().BeNull();
        (await GrantAsync(db)).GrantedCodes().Should().Equal(PriorCodes);
    }

    private static async Task<ReeveDbContext> PreviousAsync(string database, bool withWorkloads)
    {
        var db = await TestDbContextFactory.CreateAsync(database, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>()
            .MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        if (withWorkloads)
        {
            await WorkloadsTestContext.Unmigrated(db).Database.MigrateAsync(TestContext.Current.CancellationToken);
        }

        return db;
    }

    private static async Task MigrateAsync(ReeveDbContext db)
    {
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
    }

    private static Guid Member(WorkloadsDbContext workloads, DateTimeOffset createdAt)
    {
        var (instanceId, intentId) = (Guid.NewGuid(), Guid.NewGuid());
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), instanceId, Type, "controller", Installed));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(intentId, instanceId, From, To, createdAt));
        return intentId;
    }

    private static Task<int> EndIntentAsync(ReeveDbContext db, Guid intentId, string phase, string? error) =>
        db.Database.ExecuteSqlAsync(
            $"UPDATE workloads.workload_update_intents SET phase = {phase}, error = NULLIF({error ?? string.Empty}, ''), completed_at_utc = {Started.AddMinutes(5)} WHERE id = {intentId}");

    private async Task StagedUpdateAsync(
        ReeveDbContext db, Guid? recorded, string phase = "UpdatingContainers", string installedVersion = From,
        bool withRelease = true)
    {
        await StagedGrantAsync(db, StagedCodes, installedVersion, withRelease);
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_installations SET "StagedSignatureStatus" = {(int)SignatureStatus.Verified}, "StagedSignatureVersion" = {To}, "StagedVerifyingPublicKeyMlDsa65" = {"key-b"}""");
        await OperationAsync(db, repositoryId, phase, recorded);
    }

    private async Task StagedGrantAsync(
        ReeveDbContext db, string[] storedCodes, string installedVersion, bool withRelease = true)
    {
        Repository(db, repositoryId);
        if (withRelease)
        {
            db.PluginRepositoryReleases.Add(Release(repositoryId));
        }

        db.PluginInstallations.Add(new PluginInstallation(repositoryId, Type, installedVersion, actorId, Installed));
        var grant = new PluginGrant(repositoryId, Type, storedCodes, [], ["api.example.com"], Installed, installedVersion);
        grant.SetConsentedProfile(Consent("iot", "lan"), Installed);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var restorePoint = JsonSerializer.Serialize(new
        {
            ToVersion = To,
            FromVersion = From,
            TakenAtUtc = Started,
            PriorCodes,
            PriorDeviceTypes = Array.Empty<string>(),
            PriorHosts = new[] { "api.example.com" },
            StagedCodes,
            StagedDeviceTypes = Array.Empty<string>(),
            StagedHosts = new[] { "API.example.com" },
            PriorConsent = ConsentColumnJson.SerializeProfile(Consent("lan")),
            StagedConsent = ConsentColumnJson.SerializeProfile(Consent("iot", "lan")),
        });
        await db.Database.ExecuteSqlAsync(
            $"UPDATE integration.plugin_grants SET update_restore_point_json = {restorePoint}::jsonb");
    }

    private Task<int> OperationAsync(ReeveDbContext db, Guid repository, string phase, Guid? recorded) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.plugin_operations
                (id, plugin_type_id, repository_id, kind, from_version, to_version, phase, actor_user_id, replica_id,
                 started_utc, changed_utc, workload_update_intent_id)
            VALUES ({Guid.NewGuid()}, {Type}, {repository}, 'Update', {From}, {To}, {phase}, {actorId}, 'replica-1',
                {Started}, {Started}, NULLIF({recorded ?? Guid.Empty}, {Guid.Empty}))
            """);

    private async Task SubscriptionAsync(ReeveDbContext db, int attempts)
    {
        if (!await db.PluginRepositories.AnyAsync(row => row.Id == repositoryId, TestContext.Current.CancellationToken))
        {
            Repository(db, repositoryId);
        }

        var subscription = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), Type, repositoryId, From, PluginAutoUpdateMode.FollowLatestMinor, Installed);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            subscription.CountAttempt(To);
        }

        db.PluginAutoUpdateSubscriptions.Add(subscription);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_auto_update_subscriptions SET "AutoUpdateAttemptStartedUtc" = {Started}""");
    }

    private static async Task<PluginAutoUpdateSubscription> SubscriptionAsync(ReeveDbContext db) =>
        await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

    private static async Task<PluginGrant> GrantAsync(ReeveDbContext db) =>
        await db.PluginGrants.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

    private static async Task<Reeve.Pipeline.StageOutcome> CommitAsync(string database, Guid intentId)
    {
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        var repositoryId = await db.PluginInstallations.AsNoTracking()
            .Select(row => row.RepositoryId).SingleAsync(TestContext.Current.CancellationToken);
        return await new PluginVersionCommitStage(
                ScopeFactoryForTests.Handing(db, (typeof(IBusinessEvents), Substitute.For<IBusinessEvents>())),
                Substitute.For<IPluginArtifactRetention>(), new TestClock(Started),
                NullLogger<PluginVersionCommitStage>.Instance)
            .UpAsync(
                new WorkloadUpdateStageContext
                {
                    IntentId = intentId,
                    GroupInstanceId = Guid.NewGuid(),
                    GroupId = Type,
                    SourceKey = repositoryId.ToString("D"),
                    FromVersion = From,
                    ToVersion = To,
                    Workloads = [],
                },
                TestContext.Current.CancellationToken);
    }

    private static async Task UpkeepAsync(string database, ReeveDbContext db)
    {
        await using var store = TestDbContextFactory.Create(database, ensureFresh: false);
        var workloads = WorkloadsTestContext.Unmigrated(store);
        await using var services = new ServiceCollection()
            .AddSingleton<IActivePluginUpdates>(new ActivePluginUpdates(
                workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads))))
            .AddSingleton(new PluginConsentRefresh(
                Substitute.For<IWorkloadConsentEnforcer>(), Substitute.For<IClusterBus>(), NullLogger.Instance))
            .BuildServiceProvider();
        await new PluginUpkeepOperations(
                services.GetRequiredService<IServiceScopeFactory>(),
                new StoredPluginOperations(store),
                new FakeBackendReplicas("replica-2"),
                new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true)),
                TimeProvider.System,
                NullLogger<PluginUpkeepOperations>.Instance)
            .SettleAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
    }

    private static ConsentedDeploymentProfile Consent(params string[] networks) =>
        new(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal))
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["controller"] = networks },
        };

    private static IReadOnlyList<string> Networks(ConsentedDeploymentProfile? profile) =>
        profile!.AttachmentNames["controller"];

    private void Repository(ReeveDbContext db, Guid id) =>
        db.PluginRepositories.Add(new PluginRepository(
            id, $"registry.example/{id:N}", "Repository", null, true, PluginRepositoryProvider.Oci, actorId, Installed));

    private static PluginRepositoryRelease Release(Guid repository) => new(
        Guid.NewGuid(), repository, To, Installed, $$"""{"pluginTypeId":"{{Type}}","version":"{{To}}"}""",
        $"registry.example/{Type}:{To}", new string('b', 64), isYanked: false, Installed);
}
