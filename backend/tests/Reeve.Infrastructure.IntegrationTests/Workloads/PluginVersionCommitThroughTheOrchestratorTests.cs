using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core.Update;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class PluginVersionCommitThroughTheOrchestratorTests
{
    private const string GroupId = "version-commit-through-the-orchestrator";
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "1.1.0";
    private const string ArtifactDigest = "1111111111111111111111111111111111111111111111111111111111111111";

    [Fact]
    public async Task An_update_left_working_at_the_stage_completes_at_the_target_version_in_a_new_process()
    {
        const string TestName = nameof(An_update_left_working_at_the_stage_completes_at_the_target_version_in_a_new_process);
        await using var db = await TestDbContextFactory.CreateAsync(TestName);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);
        var repositoryId = await SeedPluginAsync(db);
        var pluginInstanceId = Guid.NewGuid();
        Guid intentId;
        await using (var previousBuild = BuildProvider(connectionString, new WaitingStage()))
        {
            await SeedModuleAndInstanceAsync(previousBuild, pluginInstanceId, repositoryId);
            var started = await InitiateAsync(previousBuild, pluginInstanceId, ToVersion);
            started.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, started.RefusalMessage);
            intentId = started.IntentId!.Value;
            await OpenOperationAsync(db, repositoryId, intentId);
            var waiting = await WalkOnceAsync(previousBuild, intentId);
            waiting.IsTerminal.Should().BeFalse();
            waiting.ReadStageJournal().Value!.Entries[^1].Should().Match<StageEntry>(entry =>
                entry.StageId == WaitingStage.StageId && entry.State == StageEntryState.Working);
        }

        await using var provider = BuildProvider(connectionString, replacement: null);
        await LoadWorkloadSettingsAsync(provider);
        var ended = await WalkUntilTerminalAsync(provider, intentId);

        ended.Outcome.Should().Be(WorkloadUpdateOutcome.Completed, ended.Error);
        (await ModuleVersionAsync(provider)).Should().Be(ToVersion);
        (await db.PluginGrants.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(ToVersion);
        (await db.PluginInstallations.AsNoTracking().SingleAsync()).Should().Match<PluginInstallation>(
            row => row.InstalledVersion == ToVersion && row.ArtifactSha256 == ArtifactDigest);
        var next = await InitiateAsync(provider, pluginInstanceId, "1.2.0");
        next.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, next.RefusalMessage);
    }

    private static async Task OpenOperationAsync(ReeveDbContext db, Guid repositoryId, Guid intentId)
    {
        var now = DateTimeOffset.UtcNow;
        var operation = new PluginOperation(
            PluginOperationKind.Update, GroupId, repositoryId, FromVersion, ToVersion, Guid.NewGuid(), "replica-1", now);
        operation.EnterPool(now);
        operation.StartContainerUpdate(
            new PluginOperationCandidate(ToVersion, default, null, ArtifactDigest, "{}", [], [], [], null), [intentId], now);
        db.PluginOperations.Add(operation);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedPluginAsync(ReeveDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "repository", "Repository", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), now));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, ToVersion, now, "{}", $"registry.example/{GroupId}:{ToVersion}", ArtifactDigest, isYanked: false, now));
        db.PluginGrants.Add(new PluginGrant(repositoryId, GroupId, [], [], [], now, installedVersion: FromVersion));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, GroupId, FromVersion, Guid.NewGuid(), now));
        await db.SaveChangesAsync();
        return repositoryId;
    }

    private static async Task SeedModuleAndInstanceAsync(IServiceProvider provider, Guid pluginInstanceId, Guid repositoryId)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadsSchemaMigrator>().MigrateAsync();
        await LoadWorkloadSettingsAsync(provider);
        var now = DateTimeOffset.UtcNow;
        var added = await scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>()
            .TryAddAsync(WorkloadGroup.Record(GroupId, repositoryId.ToString("D"), FromVersion, now));
        added.Should().BeTrue();
        await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .AddAsync(WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, GroupId, "adapter", now));
    }

    private static Task LoadWorkloadSettingsAsync(IServiceProvider provider) =>
        provider.GetServices<IConfigSnapshot>()
            .Single(snapshot => snapshot.Group == ConfigGroup.Workloads)
            .ReloadAsync(CancellationToken.None);

    private static async Task<WorkloadUpdateInitiationResult> InitiateAsync(
        IServiceProvider provider, Guid pluginInstanceId, string version)
    {
        await using var scope = provider.CreateAsyncScope();
        var requirements = await scope.ServiceProvider.GetRequiredService<IWorkloadRequirementsService>()
            .ForUpdateAsync(pluginInstanceId, version);
        requirements.Read.Should().NotBeNull(requirements.Message);

        return await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateInitiator>().InitiateAsync(
            new WorkloadUpdateInitiationRequest
            {
                PluginInstanceId = pluginInstanceId,
                CandidateVersion = version,
                Precondition = new WorkloadWritePrecondition { RequirementsFingerprint = requirements.Read!.Fingerprint },
            });
    }

    private static async Task<WorkloadUpdateIntent> WalkUntilTerminalAsync(IServiceProvider provider, Guid intentId)
    {
        for (var tick = 0; tick < 10; tick++)
        {
            var intent = await WalkOnceAsync(provider, intentId);
            if (intent.IsTerminal)
            {
                return intent;
            }
        }

        throw new Xunit.Sdk.XunitException($"Intent {intentId} was still open after ten walks.");
    }

    private static async Task<WorkloadUpdateIntent> WalkOnceAsync(IServiceProvider provider, Guid intentId)
    {
        var orchestratorType = typeof(GroupManifestUpdatePlanner).Assembly
            .GetType("Reeve.Workloads.Core.Update.WorkloadUpdateOrchestrator", throwOnError: true)!;
        var walk = orchestratorType.GetMethod("WalkAsync")!;

        await using (var scope = provider.CreateAsyncScope())
        {
            var intent = await scope.ServiceProvider.GetRequiredService<IWorkloadUpdateIntentRepository>()
                .GetByIdAsync(intentId);
            intent.Should().NotBeNull();
            if (intent!.IsTerminal)
            {
                return intent;
            }

            await (Task)walk.Invoke(
                scope.ServiceProvider.GetRequiredService(orchestratorType), [intent, CancellationToken.None])!;
        }

        await using var after = provider.CreateAsyncScope();
        return (await after.ServiceProvider.GetRequiredService<IWorkloadUpdateIntentRepository>().GetByIdAsync(intentId))!;
    }

    private static async Task<string?> ModuleVersionAsync(IServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var module = await scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>().GetAsync(GroupId);
        return module?.InstalledVersion;
    }

    private static ServiceProvider BuildProvider(
        string connectionString, IStage<WorkloadUpdateStageContext>? replacement)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterServices(configuration);

        if (replacement is not null)
        {
            services.Remove(services.Single(descriptor => descriptor.ImplementationType == typeof(PluginVersionCommitStage)));
            services.AddSingleton(replacement);
        }

        services.RemoveAll<IWorkloadGroupManifestSource>();
        services.AddScoped<IWorkloadGroupManifestSource, NoWorkloadsAtEveryVersion>();
        return services.BuildServiceProvider();
    }

    private sealed class WaitingStage : IStage<WorkloadUpdateStageContext>
    {
        public const string StageId = "stage.host.plugin-roll";

        public string Id => StageId;

        public StagePlacement Placement => StagePlacement.After(WorkloadUpdateStages.CommitVersion);

        public StageReversibility Reversibility => StageReversibility.IrreversibleOnceEntered("forward-migrated data");

        public StageBudget Budget => StageBudget.None;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Working("Waiting for replica-b to load the version."));

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Failed("cannot be undone"));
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
