using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ClusterOwnerRouterTests : IDisposable
{
    private const string Kind = "test.echo";

    private static readonly OwnerKey Key = PoolHostKey.Of("garage");

    private static readonly OwnerBudget Budget = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2));

    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly KeyedAsk ask = new();
    private readonly ReeveMemberAskDispatcher owner;
    private readonly ClusterOwnerRouter router;

    public ClusterOwnerRouterTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("b");
        owner = new ReeveMemberAskDispatcher(
            new ReplicaProcessIdentity(replica), new ReplicaRelayEnvelope(keys), Options.Create(new HostOptions()), NullLogger<ReeveMemberAskDispatcher>.Instance);
        router = new ClusterOwnerRouter(new ReplicaRelayEnvelope(keys), new Lazy<IClusterAsk>(() => ask), NullLogger<ClusterOwnerRouter>.Instance);
    }

    public void Dispose() => owner.Dispose();

    [Fact]
    public async Task A_request_reaches_the_owner_of_its_key_with_the_budget_s_bounds_and_its_answer_comes_back()
    {
        ask.Owners[(Key.Kind, Key.Key)] = owner;
        using var _ = owner.Handle(Kind, (body, _) => Task.FromResult("echo:" + body));

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.Ran("echo:hello"));
        ask.Asked.Should().Equal(new Asked(Key.Kind, Key.Key, Budget.Answer + router.SendOverhead, Budget.Take, Budget.OwnerWait));
    }

    [Fact]
    public async Task A_key_that_no_replica_holds_ends_as_not_run_for_want_of_an_owner()
    {
        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.NoOwner));
    }

    [Fact]
    public async Task A_request_nobody_took_ends_as_not_run()
    {
        ask.Result = AskResult.NotTaken;

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken));
    }

    [Fact]
    public async Task An_owner_that_is_stopping_answers_busy_and_the_request_ends_as_not_run()
    {
        ask.Owners[(Key.Kind, Key.Key)] = owner;
        using var _ = owner.Handle(Kind, (body, _) => Task.FromResult(body));
        await owner.StoppingAsync(CancellationToken.None);

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken));
    }

    [Fact]
    public async Task An_owner_without_a_handler_for_the_kind_ends_as_not_run()
    {
        ask.Owners[(Key.Kind, Key.Key)] = owner;

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken));
    }

    [Fact]
    public async Task A_request_too_large_for_the_relay_is_not_sent()
    {
        var answer = await router.AskOwnerAsync(Key, Kind, new string('x', ClusterAskReplicaRequestRelay.MaxPayload), Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.TooLarge));
        ask.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_largest_request_that_seals_within_the_relay_s_limit_is_sent_and_one_character_more_is_not()
    {
        ask.Result = AskResult.NotTaken;
        var envelope = new ReplicaRelayEnvelope(keys);
        var fitting = LargestFitting(envelope);

        var sent = await router.AskOwnerAsync(Key, Kind, new string('x', fitting), Budget, CancellationToken.None);
        var refused = await router.AskOwnerAsync(Key, Kind, new string('x', fitting + 1), Budget, CancellationToken.None);

        sent.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken));
        refused.Should().Be(new OwnerAnswer.NotRun(OwnerNotRunReason.TooLarge));
        ask.Asked.Should().HaveCount(1);
    }

    private static int LargestFitting(ReplicaRelayEnvelope envelope)
    {
        var low = 0;
        var high = ClusterAskReplicaRequestRelay.MaxPayload;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (envelope.SealedRequestSize(Kind, new string('x', middle), processAddressed: false) <= ClusterAskReplicaRequestRelay.MaxPayload)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    [Theory]
    [InlineData(AskOutcome.TakenUnanswered)]
    [InlineData(AskOutcome.OwnerLost)]
    public async Task A_request_taken_and_not_answered_is_unconfirmed(AskOutcome outcome)
    {
        ask.Result = outcome == AskOutcome.OwnerLost ? AskResult.OwnerLost : AskResult.TakenUnanswered;

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer));
    }

    [Fact]
    public async Task An_answer_that_carries_a_transport_error_is_an_unconfirmed_fault()
    {
        ask.Result = AskResult.AnsweredWithError("boom");

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.Fault));
    }

    [Fact]
    public async Task An_answer_that_does_not_open_is_an_unconfirmed_fault()
    {
        ask.Result = AskResult.Answered(new byte[] { 1, 2, 3 });

        var answer = await router.AskOwnerAsync(Key, Kind, "hello", Budget, CancellationToken.None);

        answer.Should().Be(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.Fault));
    }

    private sealed record Asked(string Kind, string Key, TimeSpan Timeout, TimeSpan TakeTimeout, TimeSpan OwnerWait);

    private sealed class KeyedAsk : IClusterAsk
    {
        public Dictionary<(string Kind, string Key), ReeveMemberAskDispatcher> Owners { get; } = new();

        public List<Asked> Asked { get; } = [];

        public AskResult? Result { get; set; }

        public async Task<AskResult> AskBoundedAsync(
            string kind, string key, ReadOnlyMemory<byte> request, TimeSpan timeout, TimeSpan takeTimeout, TimeSpan ownerWait, CancellationToken cancellationToken = default)
        {
            Asked.Add(new Asked(kind, key, timeout, takeTimeout, ownerWait));
            if (Result is { } result)
                return result;
            if (!Owners.TryGetValue((kind, key), out var owner))
                return AskResult.NoOwner;
            return AskResult.Answered(await owner.HandleAsync(new AskRequest(kind, key, request), cancellationToken));
        }

        public Task<AskResult> AskAsync(string kind, string key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The router asks with bounds.");

        public Task<AskResult> AskMemberAsync(string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The router addresses keys, never members.");

        public Task<AskResult> AskMemberAsync(string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, TimeSpan takeTimeout, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The router addresses keys, never members.");
    }
}
