using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class PluginVersionCommitStageTests : IDisposable
{
    private const string TypeId = "zwave";
    private const string JournaledStageId = "stage.host.plugin-roll";
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly ServiceProvider _root;
    private readonly IWorkloadClock _clock = Substitute.For<IWorkloadClock>();
    private readonly IPluginArtifactRetention _retention = Substitute.For<IPluginArtifactRetention>();
    private readonly IBusinessEvents _events = Substitute.For<IBusinessEvents>();

    public PluginVersionCommitStageTests()
    {
        var name = Guid.NewGuid().ToString();
        _root = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name))
            .AddSingleton(_events)
            .BuildServiceProvider();
        _clock.UtcNow.Returns(Now);
    }

    public void Dispose() => _root.Dispose();

    [Fact]
    public void An_open_update_that_waits_at_the_stage_finds_it_between_the_version_and_the_parameter_commit()
    {
        var pipeline = Pipeline<WorkloadUpdateStageContext>.Resolve(
        [
            new Anchor(WorkloadUpdateStages.CommitParams,
                StagePlacement.After(WorkloadUpdateStages.CommitVersion, WorkloadUpdateStages.CommitParamsOrdinal)),
            Stage(),
            new Anchor(WorkloadUpdateStages.CommitVersion, StagePlacement.First),
        ]);

        pipeline.Order.Should().Equal(WorkloadUpdateStages.CommitVersion, JournaledStageId, WorkloadUpdateStages.CommitParams);
        pipeline.FirstIrreversibleStageId.Should().Be(JournaledStageId);
    }

    [Fact]
    public async Task The_stage_commits_the_candidate_once_and_a_repeated_call_changes_nothing()
    {
        var repository = await SeedInstalledAsync("1.0.0");
        var intent = await OpenRolloutAsync(repository, "1.1.0");

        var first = await UpAsync(intent, "1.1.0");
        var committed = (await RowsAsync()).Should().ContainSingle().Subject;
        _clock.UtcNow.Returns(Now.AddMinutes(1));
        var second = await UpAsync(intent, "1.1.0");

        first.Kind.Should().Be(StageOutcomeKind.Done);
        second.Kind.Should().Be(StageOutcomeKind.Done);
        committed.InstalledVersion.Should().Be("1.1.0");
        committed.SignatureStatus.Should().Be(SignatureStatus.Verified);
        committed.VerifyingPublicKeyMlDsa65.Should().Be("key-b");
        committed.ArtifactSha256.Should().Be(new string('1', 64));
        committed.ArtifactManifestJson.Should().Be("{}");
        var grant = (await GrantsAsync()).Should().ContainSingle().Subject;
        grant.InstalledVersion.Should().Be("1.1.0");
        grant.GrantedCodes().Should().Equal("http.outbound");
        grant.GrantedHosts().Should().Equal("api.example.com");
        grant.UpdatedAtUtc.Should().Be(Now, "the second call finds the operation committed");
        var operation = await OperationAsync();
        operation.CommittedUtc.Should().Be(Now);
        operation.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_committed_install_tells_of_the_plugin_type_once()
    {
        var intent = await OpenRolloutAsync(Guid.NewGuid(), "1.1.0");

        await UpAsync(intent, "1.1.0");
        await UpAsync(intent, "1.1.0");

        _events.Received(1).Raise(Arg.Any<ReeveDbContext>(), Arg.Is<PluginTypeChanged>(happened => happened.TypeId == TypeId));
    }

    [Fact]
    public async Task A_committed_version_starts_the_reclaim_of_the_versions_before_the_replaced_one()
    {
        var repository = await SeedInstalledAsync("1.0.0");
        var intent = await OpenRolloutAsync(repository, "1.1.0");
        var reclaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retention.ReclaimAsync(repository, TypeId, "1.1.0", "1.0.0", CancellationToken.None).Returns(_ =>
        {
            reclaimed.TrySetResult();
            return Task.CompletedTask;
        });

        await UpAsync(intent, "1.1.0");

        await reclaimed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task An_application_update_passes_without_recording_a_plugin()
    {
        var outcome = await UpAsync(Guid.NewGuid(), "1.1.0", ApplicationManifestSource.SourceKey);

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        (await RowsAsync()).Should().BeEmpty();
        _retention.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_no_open_operation_owns_fails_and_writes_nothing()
    {
        var repository = await SeedInstalledAsync("1.0.0");
        await OpenRolloutAsync(repository, "1.1.0");

        var outcome = await UpAsync(Guid.NewGuid(), "1.1.0");

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        (await RowsAsync()).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
        (await GrantsAsync()).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
        _retention.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_that_names_no_repository_fails_the_stage_and_writes_nothing()
    {
        await SeedInstalledAsync("1.0.0");
        var intent = await OpenRolloutAsync(null, "1.1.0");

        var outcome = await UpAsync(intent, "1.1.0");

        outcome.Kind.Should().Be(StageOutcomeKind.Failed);
        (await RowsAsync()).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task An_update_to_another_repository_records_the_candidate_there_and_retires_the_old_source()
    {
        await SeedInstalledAsync("1.0.0");
        var newRepository = Guid.NewGuid();
        var intent = await OpenRolloutAsync(newRepository, "2.0.0");

        await UpAsync(intent, "2.0.0");

        (await GrantsAsync()).Should().ContainSingle().Which.RepositoryId.Should().Be(newRepository);
        (await RowsAsync()).Should().ContainSingle().Which.Should().Match<PluginInstallation>(
            row => row.RepositoryId == newRepository && row.InstalledVersion == "2.0.0");
    }

    private PluginVersionCommitStage Stage() => new(
        _root.GetRequiredService<IServiceScopeFactory>(), _retention, _clock, NullLogger<PluginVersionCommitStage>.Instance);

    private async Task<StageOutcome> UpAsync(Guid intentId, string version, string? sourceKey = null) => await Stage().UpAsync(
        new WorkloadUpdateStageContext
        {
            IntentId = intentId,
            GroupInstanceId = Guid.NewGuid(),
            GroupId = TypeId,
            SourceKey = sourceKey ?? Guid.NewGuid().ToString("D"),
            FromVersion = "1.0.0",
            ToVersion = version,
            Workloads = [],
        },
        CancellationToken.None);

    private async Task<Guid> SeedInstalledAsync(string version)
    {
        var repository = Guid.NewGuid();
        await SeedAsync(db =>
        {
            db.PluginGrants.Add(new PluginGrant(repository, TypeId, [], [], [], Now, installedVersion: version));
            db.PluginInstallations.Add(new PluginInstallation(repository, TypeId, version, Guid.NewGuid(), Now));
        });
        return repository;
    }

    private async Task<Guid> OpenRolloutAsync(Guid? repository, string version)
    {
        var intent = Guid.NewGuid();
        var operation = new PluginOperation(
            PluginOperationKind.Update, TypeId, repository, "1.0.0", version, Guid.NewGuid(), "replica-1", Now);
        operation.EnterPool(Now);
        operation.StartContainerUpdate(
            new PluginOperationCandidate(
                version, SignatureStatus.Verified, "key-b", new string('1', 64), "{}",
                ["http.outbound"], [], ["api.example.com"], null),
            [intent], Now);
        await SeedAsync(db => db.PluginOperations.Add(operation));
        return intent;
    }

    private async Task<PluginOperation> OperationAsync()
    {
        await using var scope = _root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginOperations.AsNoTracking().SingleAsync();
    }

    private async Task SeedAsync(Action<ReeveDbContext> seed)
    {
        await using var scope = _root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private async Task<List<PluginInstallation>> RowsAsync()
    {
        await using var scope = _root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking().ToListAsync();
    }

    private async Task<List<PluginGrant>> GrantsAsync()
    {
        await using var scope = _root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginGrants.AsNoTracking().ToListAsync();
    }

    private sealed class Anchor(string id, StagePlacement placement) : IStage<WorkloadUpdateStageContext>
    {
        public string Id => id;

        public StagePlacement Placement => placement;

        public StageReversibility Reversibility => StageReversibility.Reversible;

        public StageBudget Budget => StageBudget.None;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);
    }
}
