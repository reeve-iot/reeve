using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotActiveReaderTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();

    public void Dispose() => world.Dispose();

    private static AppliedSnapshotStore StoreOn(ReeveDbContext db) =>
        new(db, Substitute.For<IChangeLog>(), TimeProvider.System);

    [Fact]
    public async Task The_active_version_of_a_feature_this_replica_does_not_declare_is_read_and_installed()
    {
        const string name = nameof(The_active_version_of_a_feature_this_replica_does_not_declare_is_read_and_installed);
        await using var db = await TestDbContextFactory.CreateAsync(name);
        var store = StoreOn(db);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "first"), ("Limit", "2")));
        await store.ActivateAsync(await world.CandidateAsync(("Name", "second"), ("Limit", "3")));

        var state = await world.ActiveReader(name).ReadAsync([Feature]);

        var installed = state.Features[Feature];
        installed.Version.Should().Be(2);
        installed.Record.Should().BeOfType<AppliedSnapshotTestConfig>().Which.Name.Should().Be("second");
    }

    [Fact]
    public async Task A_feature_with_no_active_version_is_absent_so_it_runs_on_its_rows()
    {
        const string name = nameof(A_feature_with_no_active_version_is_absent_so_it_runs_on_its_rows);
        await using var db = await TestDbContextFactory.CreateAsync(name);

        var state = await world.ActiveReader(name).ReadAsync([Feature]);

        state.Features.Should().BeEmpty();
    }

    [Fact]
    public async Task A_released_feature_is_absent_and_names_when_it_was_released_so_a_replica_rereads_the_seeded_rows()
    {
        const string name = nameof(A_released_feature_is_absent_and_names_when_it_was_released_so_a_replica_rereads_the_seeded_rows);
        await using var db = await TestDbContextFactory.CreateAsync(name);
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "first")));
        await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), world.Time)
            .RunAsync(db, Substitute.For<IChangeLog>(), "r2", CancellationToken.None);

        var state = await world.ActiveReader(name).ReadAsync([Feature]);

        state.Features.Should().BeEmpty();
        state.Released.Should().Equal(new Dictionary<string, DateTimeOffset> { [Feature] = world.Time.GetUtcNow() });
    }
}
