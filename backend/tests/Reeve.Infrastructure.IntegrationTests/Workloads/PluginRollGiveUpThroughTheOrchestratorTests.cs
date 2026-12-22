using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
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
public sealed class PluginRollGiveUpThroughTheOrchestratorTests
{
    private const string GroupId = "give-up-through-the-orchestrator";
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "1.1.0";
    private const string GivenUp = "given up by test";

    [Fact]
    public async Task A_host_stage_after_the_version_commit_that_fails_ends_the_intent_rollback_failed_with_nothing_undone()
    {
        const string TestName = nameof(A_host_stage_after_the_version_commit_that_fails_ends_the_intent_rollback_failed_with_nothing_undone);
        await using var db = await TestDbContextFactory.CreateAsync(TestName);
        var calls = new StageCalls();
        await using var provider = BuildProvider(TestDbContextFactory.ConnectionStringForTestDatabase(TestName), calls);
        var pluginInstanceId = Guid.NewGuid();
        await SeedModuleAndInstanceAsync(provider, pluginInstanceId);

        var started = await InitiateAsync(provider, pluginInstanceId, ToVersion);
        started.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, started.RefusalMessage);

        var ended = await WalkUntilTerminalAsync(provider, started.IntentId!.Value);

        calls.Up.Should().Be(1, "the walk must have reached the replaced stage for its answer to mean anything");
        ended.Outcome.Should().Be(WorkloadUpdateOutcome.RollbackFailed);
        ended.Error.Should().Contain(GivenUp, "the operator reads why the update ended in the intent's error");
        ended.Direction.Should().Be(WorkloadUpdateDirection.Forward, "a walk that never turned rolled nothing back");
        var journal = ended.ReadStageJournal().Value;
        journal.Should().NotBeNull();
        journal!.Entries.Should().NotContain(e => e.Direction == PipelineDirection.Compensating);
        journal.Entries[^1].Should().Match<StageEntry>(e =>
            e.StageId == PluginRollStage.StageId && e.State == StageEntryState.Failed);
        calls.Down.Should().Be(0);
        (await ModuleVersionAsync(provider)).Should().Be(ToVersion, "the version commit before the stage is not undone");

        var next = await InitiateAsync(provider, pluginInstanceId, "1.2.0");
        next.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, next.RefusalMessage);
    }

    [Fact]
    public async Task After_give_up_the_library_ends_the_intent_rollback_failed_and_a_new_update_of_the_instance_can_start()
    {
        const string TestName = nameof(After_give_up_the_library_ends_the_intent_rollback_failed_and_a_new_update_of_the_instance_can_start);
        await using var db = await TestDbContextFactory.CreateAsync(TestName);
        await using var provider = BuildProvider(TestDbContextFactory.ConnectionStringForTestDatabase(TestName), calls: null);
        var pluginInstanceId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        await SeedModuleAndInstanceAsync(provider, pluginInstanceId);
        var started = await InitiateAsync(provider, pluginInstanceId, ToVersion);
        started.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, started.RefusalMessage);
        var intentId = started.IntentId!.Value;

        var reached = await WalkOnceAsync(provider, intentId);
        reached.IsTerminal.Should().BeFalse("the roll sends nothing while the census cannot be read");
        reached.CurrentStage.Should().Be(PluginRollStage.StageId);

        await using (var scope = provider.CreateAsyncScope())
        {
            var actions = scope.ServiceProvider.GetRequiredService<IPluginRollActions>();
            var roll = await actions.ReadAsync(intentId, CancellationToken.None);
            roll.Status.Should().Be(PluginRollActionStatus.Ok, roll.Message);
            roll.Roll!.PluginTypeId.Should().Be(GroupId, "the stage adopted the row of the instance's plugin type");

            var givenUp = await actions.GiveUpAsync(intentId, actor, CancellationToken.None);
            givenUp.Status.Should().Be(PluginRollActionStatus.Ok, givenUp.Message);
        }

        var ended = await WalkUntilTerminalAsync(provider, intentId);

        ended.Outcome.Should().Be(WorkloadUpdateOutcome.RollbackFailed);
        ended.Direction.Should().Be(WorkloadUpdateDirection.Forward);
        ended.Error.Should().Contain($"given up by {actor}").And.Contain("before its first turn");
        (await ModuleVersionAsync(provider)).Should().Be(ToVersion, "the version commit before the stage is not undone");
        (await db.AuditEntries.AsNoTracking()
                .CountAsync(e => e.EventType == PluginRollActions.GivenUpAction && e.UserId == actor))
            .Should().Be(1, "the Give up is audited with its actor");

        var next = await InitiateAsync(provider, pluginInstanceId, "1.2.0");
        next.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started, next.RefusalMessage);
    }

    private static async Task SeedModuleAndInstanceAsync(IServiceProvider provider, Guid pluginInstanceId)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadsSchemaMigrator>().MigrateAsync();
        await scope.ServiceProvider.GetServices<IConfigSnapshot>()
            .Single(snapshot => snapshot.Group == ConfigGroup.Workloads)
            .ReloadAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var added = await scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>()
            .TryAddAsync(WorkloadGroup.Record(GroupId, Guid.NewGuid().ToString(), FromVersion, now));
        added.Should().BeTrue();
        await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .AddAsync(WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, GroupId, "adapter", now));
    }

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

    private static ServiceProvider BuildProvider(string connectionString, StageCalls? calls)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);

        if (calls is not null)
        {
            var roll = services.Single(d =>
                d.ServiceType == typeof(IStage<WorkloadUpdateStageContext>) && d.ImplementationFactory is not null);
            services.Remove(roll);
            services.AddSingleton<IStage<WorkloadUpdateStageContext>>(sp =>
                new GivingUpStage((IStage<WorkloadUpdateStageContext>)roll.ImplementationFactory!(sp), calls));
        }
        else
        {
            var census = Substitute.For<IPluginRollCensus>();
            census.ReadAsync(Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("the census is not under test"));
            services.RemoveAll<IPluginRollCensus>();
            services.AddSingleton(census);
        }

        services.RemoveAll<IWorkloadGroupManifestSource>();
        services.AddScoped<IWorkloadGroupManifestSource, NoWorkloadsAtEveryVersion>();
        return services.BuildServiceProvider();
    }

    private sealed class StageCalls
    {
        public int Up;
        public int Down;
    }

    private sealed class GivingUpStage(IStage<WorkloadUpdateStageContext> replaced, StageCalls calls)
        : IStage<WorkloadUpdateStageContext>
    {
        public string Id { get; } = replaced.Id == PluginRollStage.StageId
            ? replaced.Id
            : throw new InvalidOperationException($"Replaced '{replaced.Id}', not the plugin roll.");

        public StagePlacement Placement => replaced.Placement;

        public StageReversibility Reversibility => replaced.Reversibility;

        public StageBudget Budget => replaced.Budget;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Up);
            return ValueTask.FromResult(StageOutcome.Failed(GivenUp));
        }

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Down);
            return ValueTask.FromResult(StageOutcome.Done);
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
