using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotEffectsTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();

    public void Dispose() => world.Dispose();

    private async Task<AppliedSnapshotVersionRecord> ActivatedAsync(ReeveDbContext db, params (string Key, string? Value)[] section)
    {
        var store = new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System);
        await store.ActivateAsync(await world.CandidateAsync(section));
        return (await store.ListVersionsAsync(Feature)).Single();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_effects_receive_the_activated_record_with_inline_and_referenced_secrets_resolved_on_this_replica(bool managed)
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_effects_receive_the_activated_record_with_inline_and_referenced_secrets_resolved_on_this_replica)}_{managed}");
        world.Resolver.Values["vault:kv/app#token"] = "vault-secret-value";
        var version = await ActivatedAsync(db, ("Name", "a"), ("Limit", "9"), ("Token_REF", "vault:kv/app#token"), ("Endpoints:0:Password", "inline-secret-value"));

        await world.Execution(managed).RunEffectsAsync(version, CancellationToken.None);

        var received = world.Feature.EffectsConfigs.Should().ContainSingle().Subject;
        received.Name.Should().Be("a");
        received.Limit.Should().Be(9);
        received.Token.Should().Be("vault-secret-value");
        received.Endpoints!.Single().Password.Should().Be("inline-secret-value");
    }

    [Fact]
    public async Task Effects_do_not_run_when_the_activated_record_cannot_be_resolved_on_this_replica_and_the_reason_names_the_field()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Effects_do_not_run_when_the_activated_record_cannot_be_resolved_on_this_replica_and_the_reason_names_the_field));
        var version = await ActivatedAsync(db, ("Name", "a"), ("Token_REF", "vault:kv/app#gone"));

        var run = () => world.Execution(false).RunEffectsAsync(version, CancellationToken.None);

        var failure = await run.Should().ThrowAsync<AppliedSnapshotEffectsException>();
        failure.Which.Message.Should().Contain("Token").And.Contain("vault:kv/app#gone");
        world.Feature.EffectsConfigs.Should().BeEmpty();
    }
}
