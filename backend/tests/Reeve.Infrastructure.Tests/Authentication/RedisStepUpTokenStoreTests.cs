using System.Collections.Concurrent;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class RedisStepUpTokenStoreTests
{
    [Fact]
    public void A_token_minted_against_one_store_redeems_against_another_sharing_the_backend()
    {
        var backend = new FakeRedisBackend();
        var replicaA = new RedisStepUpTokenStore(backend.Multiplexer);
        var replicaB = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();

        var token = replicaA.Mint(userId, StepUpPurpose.DisableTwoFactor);

        replicaB.TryRedeem(token, userId, StepUpPurpose.DisableTwoFactor).Should().BeTrue();
        replicaA.TryRedeem(token, userId, StepUpPurpose.DisableTwoFactor).Should().BeFalse(
            "redemption on either replica must consume it for both");
    }

    [Fact]
    public void Two_replicas_redeeming_the_same_token_at_once_cannot_both_succeed()
    {
        var backend = new FakeRedisBackend();
        var replicaA = new RedisStepUpTokenStore(backend.Multiplexer);
        var replicaB = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();

        var token = replicaA.Mint(userId, StepUpPurpose.DisableTwoFactor);

        var concurrent = false;
        backend.InterleaveOnceAfterTheNextRead(
            () => concurrent = replicaB.TryRedeem(token, userId, StepUpPurpose.DisableTwoFactor));

        var mine = replicaA.TryRedeem(token, userId, StepUpPurpose.DisableTwoFactor);

        new[] { mine, concurrent }.Count(redeemed => redeemed).Should().Be(1,
            "a single-use token racing two replicas must authorise the action exactly once");
    }

    [Fact]
    public void Purpose_and_user_are_enforced_across_replicas()
    {
        var backend = new FakeRedisBackend();
        var replicaA = new RedisStepUpTokenStore(backend.Multiplexer);
        var replicaB = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();
        var someoneElse = Guid.NewGuid();

        var forPeeking = replicaA.Mint(userId, StepUpPurpose.RegenerateBackupCodes);
        replicaB.TryPeek(forPeeking, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeTrue(
            "the arrangement must be one the peek can actually read — otherwise the refusal below "
            + "would pass for a token that simply is not there");
        replicaB.TryPeek(forPeeking, someoneElse, StepUpPurpose.RegenerateBackupCodes).Should().BeFalse(
            "the user is half the binding, and a laxer peek would admit a stranger's token to the "
            + "refusal that runs BEFORE the password is evaluated");

        replicaB.TryRedeem(replicaA.Mint(userId, StepUpPurpose.RegenerateBackupCodes), userId, StepUpPurpose.DisableTwoFactor)
            .Should().BeFalse("the purpose is the other half");
        replicaB.TryRedeem(replicaA.Mint(userId, StepUpPurpose.RegenerateBackupCodes), someoneElse, StepUpPurpose.RegenerateBackupCodes)
            .Should().BeFalse(
                "the right action for the WRONG account — a case this store must refuse too, "
                + "now that it is the only store production runs");
    }

    [Fact]
    public void A_peek_crosses_replicas_without_consuming_the_token()
    {
        var backend = new FakeRedisBackend();
        var replicaA = new RedisStepUpTokenStore(backend.Multiplexer);
        var replicaB = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();

        var token = replicaA.Mint(userId, StepUpPurpose.RegenerateBackupCodes);

        replicaB.TryPeek(token, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeTrue();
        replicaB.TryPeek(token, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeTrue();
        replicaB.TryPeek(token, userId, StepUpPurpose.DisableTwoFactor).Should().BeFalse(
            "the peek carries the same purpose binding the redemption does");
        replicaA.TryRedeem(token, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeTrue(
            "no peek may have spent it");
    }

    [Fact]
    public void An_unknown_or_blank_token_is_refused_by_peek_and_redemption()
    {
        var backend = new FakeRedisBackend();
        var store = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();

        store.TryPeek("not-a-token", userId, StepUpPurpose.RegenerateBackupCodes).Should().BeFalse();
        store.TryPeek(string.Empty, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeFalse();
        store.TryRedeem("not-a-token", userId, StepUpPurpose.RegenerateBackupCodes).Should().BeFalse();
        store.TryRedeem(string.Empty, userId, StepUpPurpose.RegenerateBackupCodes).Should().BeFalse();
    }

    [Fact]
    public void A_redeemed_token_no_longer_peeks_on_any_replica()
    {
        var backend = new FakeRedisBackend();
        var replicaA = new RedisStepUpTokenStore(backend.Multiplexer);
        var replicaB = new RedisStepUpTokenStore(backend.Multiplexer);
        var userId = Guid.NewGuid();
        var token = replicaA.Mint(userId, StepUpPurpose.DisableTwoFactor);

        replicaA.TryRedeem(token, userId, StepUpPurpose.DisableTwoFactor).Should().BeTrue();
        replicaB.TryPeek(token, userId, StepUpPurpose.DisableTwoFactor).Should().BeFalse();
    }

    private sealed class FakeRedisBackend
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);
        private Action? _interleaved;

        public IConnectionMultiplexer Multiplexer => NewConnection();

        public void InterleaveOnceAfterTheNextRead(Action action) => _interleaved = action;

        private void RunInterleavedRedemption()
        {
            var pending = Interlocked.Exchange(ref _interleaved, null);
            pending?.Invoke();
        }

        private IConnectionMultiplexer NewConnection()
        {
            var db = Substitute.For<IDatabase>();

            db.StringSet(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<Expiration>(),
                    Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>())
                .Returns(ci =>
                {
                    _store[((RedisKey)ci[0]).ToString()] = ((RedisValue)ci[1]).ToString();
                    return true;
                });

            db.StringGet(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci =>
                {
                    var found = _store.TryGetValue(((RedisKey)ci[0]).ToString(), out var v)
                        ? (RedisValue)v
                        : RedisValue.Null;
                    RunInterleavedRedemption();
                    return found;
                });

            db.StringGetDelete(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci =>
                {
                    var taken = _store.TryRemove(((RedisKey)ci[0]).ToString(), out var v)
                        ? (RedisValue)v
                        : RedisValue.Null;
                    RunInterleavedRedemption();
                    return taken;
                });

            db.KeyDelete(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci => _store.TryRemove(((RedisKey)ci[0]).ToString(), out _));

            var connection = Substitute.For<IConnectionMultiplexer>();
            connection.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
            return connection;
        }
    }
}
