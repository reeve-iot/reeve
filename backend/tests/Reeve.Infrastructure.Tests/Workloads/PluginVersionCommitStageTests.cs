using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Applications;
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

    public PluginVersionCommitStageTests()
    {
        var name = Guid.NewGuid().ToString();
        _root = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name))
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
    public async Task The_stage_records_the_version_once_and_a_repeated_call_changes_nothing()
    {
        var repository = await SeedInstalledAsync("1.0.0");
        await ReleaseAsync(repository, "1.1.0");

        var first = await UpAsync(repository.ToString("D"), "1.1.0");
        var committed = (await RowsAsync()).Should().ContainSingle().Subject;
        _clock.UtcNow.Returns(Now.AddMinutes(1));
        var second = await UpAsync(repository.ToString("D"), "1.1.0");

        first.Kind.Should().Be(StageOutcomeKind.Done);
        second.Kind.Should().Be(StageOutcomeKind.Done);
        committed.InstalledVersion.Should().Be("1.1.0");
        committed.ArtifactSha256.Should().Be(new string('1', 64));
        committed.ArtifactManifestJson.Should().Be("{}");
        var grant = (await GrantsAsync()).Should().ContainSingle().Subject;
        grant.InstalledVersion.Should().Be("1.1.0");
        grant.UpdatedAtUtc.Should().Be(Now, "the second call finds the version recorded");
        (await RowsAsync()).Should().ContainSingle().Which.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_committed_version_starts_the_reclaim_of_the_versions_before_the_replaced_one()
    {
        var repository = await SeedInstalledAsync("1.0.0");
        await ReleaseAsync(repository, "1.1.0");
        var reclaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retention.ReclaimAsync(repository, TypeId, "1.1.0", "1.0.0", CancellationToken.None).Returns(_ =>
        {
            reclaimed.TrySetResult();
            return Task.CompletedTask;
        });

        await UpAsync(repository.ToString("D"), "1.1.0");

        await reclaimed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task An_application_update_passes_without_recording_a_plugin()
    {
        var outcome = await UpAsync(ApplicationManifestSource.SourceKey, "1.1.0");

        outcome.Kind.Should().Be(StageOutcomeKind.Done);
        (await RowsAsync()).Should().BeEmpty();
        _retention.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_key_that_is_not_a_repository_id_is_refused()
    {
        var act = () => UpAsync("bundled", "1.1.0");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not a repository id*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-digest")]
    public async Task Without_a_release_that_names_the_artifact_nothing_is_written_and_the_stage_throws(string? digest)
    {
        var repository = await SeedInstalledAsync("1.0.0");
        if (digest is not null)
        {
            await ReleaseAsync(repository, "1.1.0", digest);
        }

        var act = () => UpAsync(repository.ToString("D"), "1.1.0");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no release with an artifact digest*");
        (await RowsAsync()).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
        (await GrantsAsync()).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
        _retention.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_from_another_repository_retires_the_old_source_and_a_late_one_from_it_is_not_recorded()
    {
        var oldRepository = await SeedInstalledAsync("1.0.0");
        var newRepository = Guid.NewGuid();
        await SeedAsync(db => db.PluginGrants.Add(new PluginGrant(newRepository, TypeId, [], [], [], Now)));
        await ReleaseAsync(newRepository, "2.0.0");
        await ReleaseAsync(oldRepository, "1.1.0");

        await UpAsync(newRepository.ToString("D"), "2.0.0");
        var late = await UpAsync(oldRepository.ToString("D"), "1.1.0");

        late.Kind.Should().Be(StageOutcomeKind.Done);
        (await GrantsAsync()).Should().ContainSingle().Which.RepositoryId.Should().Be(newRepository);
        (await RowsAsync()).Should().ContainSingle().Which.Should().Match<PluginInstallation>(
            row => row.RepositoryId == newRepository && row.InstalledVersion == "2.0.0");
    }

    private PluginVersionCommitStage Stage() => new(
        _root.GetRequiredService<IServiceScopeFactory>(), _retention, _clock, NullLogger<PluginVersionCommitStage>.Instance);

    private async Task<StageOutcome> UpAsync(string sourceKey, string version) => await Stage().UpAsync(
        new WorkloadUpdateStageContext
        {
            IntentId = Guid.NewGuid(),
            GroupInstanceId = Guid.NewGuid(),
            GroupId = TypeId,
            SourceKey = sourceKey,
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

    private Task ReleaseAsync(Guid repository, string version, string? digest = null) =>
        SeedAsync(db => db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repository, version, Now, "{}", "registry.example/zwave:" + version,
            digest ?? new string('1', 64), isYanked: false, Now)));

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
