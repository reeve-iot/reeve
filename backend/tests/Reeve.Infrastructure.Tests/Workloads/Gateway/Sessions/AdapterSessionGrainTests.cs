using AwesomeAssertions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

public sealed class AdapterSessionGrainTests
{
    private static readonly DateTimeOffset Noon = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeBackendReplicas replicas = new("a", Noon);
    private readonly ReplicaInfo b = new("b", "test", "127.0.0.2", Noon);
    private readonly StoredAdapterSession store = new();

    public AdapterSessionGrainTests() => replicas.Active = [replicas.Self, b];

    [Fact]
    public async Task The_newest_session_holds_and_the_older_one_is_named_as_superseded()
    {
        var grain = Activate();
        var older = SessionOn(replicas.Self, Noon);
        var newer = SessionOn(b, Noon.AddSeconds(1));

        (await grain.OpenAsync(older)).Should().BeNull();
        (await grain.WhereAsync()).Should().Be("a");
        (await grain.OpenAsync(newer)).Should().Be(older);

        (await grain.WhereAsync()).Should().Be("b");
        (await Activate().WhereAsync()).Should().Be("b");
    }

    [Fact]
    public async Task A_session_told_late_is_itself_superseded_by_the_newer_one()
    {
        var grain = Activate();
        var older = SessionOn(replicas.Self, Noon);
        await grain.OpenAsync(SessionOn(b, Noon.AddSeconds(1)));

        (await grain.OpenAsync(older)).Should().Be(older);

        (await grain.WhereAsync()).Should().Be("b");
    }

    [Fact]
    public async Task A_session_of_a_replica_that_is_gone_or_was_started_again_is_nowhere_and_supersedes_nothing()
    {
        var grain = Activate();
        await grain.OpenAsync(SessionOn(b, Noon.AddMinutes(1)));

        replicas.Active = [replicas.Self];
        (await grain.WhereAsync()).Should().BeNull();
        replicas.Active = [replicas.Self, b with { StartedAt = Noon.AddSeconds(30) }];
        (await grain.WhereAsync()).Should().BeNull();

        (await grain.OpenAsync(SessionOn(replicas.Self, Noon))).Should().BeNull();
        (await grain.WhereAsync()).Should().Be("a");
    }

    [Fact]
    public async Task Only_the_session_that_holds_can_close()
    {
        var grain = Activate();
        var older = SessionOn(replicas.Self, Noon);
        var newer = SessionOn(b, Noon.AddSeconds(1));
        await grain.OpenAsync(older);
        await grain.OpenAsync(newer);

        await grain.CloseAsync(older.SessionId);
        (await grain.WhereAsync()).Should().Be("b");
        await grain.CloseAsync(newer.SessionId);

        (await grain.WhereAsync()).Should().BeNull();
        store.Held.Should().BeNull();
        store.Writes.Should().Be(3);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "a")]
    public async Task After_a_write_that_failed_the_stored_state_is_read_again(bool onlyTheAnswerWasLost, string? stored)
    {
        var grain = Activate();
        var session = SessionOn(replicas.Self, Noon);
        store.Fault = onlyTheAnswerWasLost ? StoredAdapterSession.WriteFault.AnswerLost : StoredAdapterSession.WriteFault.NotStored;
        await grain.Invoking(open => open.OpenAsync(session)).Should().ThrowAsync<TimeoutException>();

        store.Unreadable = true;
        await grain.Invoking(open => open.WhereAsync()).Should().ThrowAsync<TimeoutException>();
        store.Unreadable = false;
        (await grain.WhereAsync()).Should().Be(stored);

        store.Fault = StoredAdapterSession.WriteFault.None;
        (await grain.OpenAsync(session)).Should().BeNull();
        (await grain.WhereAsync()).Should().Be("a");
    }

    private static HeldAdapterSession SessionOn(ReplicaInfo replica, DateTimeOffset connectedAt) =>
        new(replica.ReplicaId, replica.StartedAt, Guid.NewGuid(), connectedAt);

    private AdapterSessionGrain Activate() => new(store.Load(), replicas);
}
