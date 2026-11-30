using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotStatusReaderTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => world.Dispose();

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, Substitute.For<IChangeLog>(), time);

    [Fact]
    public async Task The_status_names_the_active_version_with_its_number_sha_and_activation_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_status_names_the_active_version_with_its_number_sha_and_activation_time));
        var candidate = await world.CandidateAsync(("Name", "a"));
        await StoreOn(db).ActivateAsync(candidate);

        var status = (await new EfAppliedSnapshotStatusReader(db).ReadAsync(CancellationToken.None)).Single();

        status.Feature.Should().Be(Feature);
        status.Active.Should().Be(new AppliedSnapshotActiveVersion(1, candidate.Sha, time.GetUtcNow()));
        status.PendingReason.Should().BeNull();
    }

    [Fact]
    public async Task A_pending_declaration_shows_its_reason_and_since_when_beside_the_active_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_pending_declaration_shows_its_reason_and_since_when_beside_the_active_version));
        var store = StoreOn(db);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "a")));
        time.Advance(TimeSpan.FromMinutes(5));
        var pending = await world.CandidateAsync(("Name", "b"));
        await store.RecordRefusalAsync(Feature, pending.Sha, "provider_in_use", "in use");

        var status = (await new EfAppliedSnapshotStatusReader(db).ReadAsync(CancellationToken.None)).Single();

        status.Active!.Version.Should().Be(1);
        status.PendingSha.Should().Be(pending.Sha);
        status.PendingCode.Should().Be("provider_in_use");
        status.PendingReason.Should().Be("in use");
        status.PendingSinceUtc.Should().Be(time.GetUtcNow());
    }

    [Fact]
    public async Task Failing_effects_and_a_release_are_shown_apart_from_a_pending_declaration()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Failing_effects_and_a_release_are_shown_apart_from_a_pending_declaration));
        var store = StoreOn(db);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "a")));
        await store.RecordEffectsFailureAsync(Feature, 1, "The effects failed.");

        var status = (await new EfAppliedSnapshotStatusReader(db).ReadAsync(CancellationToken.None)).Single();

        status.PendingSha.Should().BeNull();
        status.PendingReason.Should().BeNull();
        status.EffectsError.Should().Be("The effects failed.");
        status.EffectsFailingSinceUtc.Should().Be(time.GetUtcNow());
        status.ReleasedBy.Should().BeNull();
    }
}
