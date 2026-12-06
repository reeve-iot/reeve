using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class RedisBabyMonitorStateStoreAmbiguousCommitTests
{
    [Fact]
    public async Task Exec_timeout_uses_readback_to_confirm_the_exact_write()
    {
        (await CommitAfterAmbiguousExecAsync(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Sent), true))
            .Should().Be(BabyMonitorCommitOutcome.Committed);
    }

    [Fact]
    public async Task Exec_connection_failure_uses_readback_to_confirm_the_exact_write()
    {
        (await CommitAfterAmbiguousExecAsync(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "socket failure", null, CommandStatus.Unknown), true))
            .Should().Be(BabyMonitorCommitOutcome.Committed);
    }

    [Fact]
    public async Task Exec_timeout_with_different_readback_is_lost()
    {
        (await CommitAfterAmbiguousExecAsync(new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Sent), false))
            .Should().Be(BabyMonitorCommitOutcome.Lost);
    }

    [Fact]
    public async Task Exec_that_never_answers_is_abandoned_at_the_commit_timeout_and_the_readback_decides()
    {
        var (redis, db, transaction, written) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(new TaskCompletionSource<bool>().Task);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(_ => written());
        var time = new FakeTimeProvider();

        var commit = Commit(redis, time);
        time.Advance(RedisBabyMonitorStateStore.CommitTimeout);

        (await commit.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(BabyMonitorCommitOutcome.Committed);
    }

    [Fact]
    public async Task Readback_that_never_answers_fails_the_commit_at_the_commit_timeout()
    {
        var (redis, db, transaction, _) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns<Task<bool>>(_ => throw new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Sent));
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(new TaskCompletionSource<RedisValue>().Task);
        var time = new FakeTimeProvider();

        var commit = Commit(redis, time);
        time.Advance(RedisBabyMonitorStateStore.CommitTimeout);

        await Record.ExceptionAsync(() => commit.WaitAsync(TimeSpan.FromSeconds(10)));
        commit.IsFaulted.Should().BeTrue();
        commit.Exception!.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_refused_set_is_lost_without_a_readback()
    {
        var (redis, db, transaction, _) = Substitutes(setApplied: false);
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(true);

        (await Commit(redis, TimeProvider.System)).Should().Be(BabyMonitorCommitOutcome.Lost);

        _ = db.DidNotReceive().StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task An_applied_set_is_committed_without_a_readback()
    {
        var (redis, db, transaction, _) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(true);

        (await Commit(redis, TimeProvider.System)).Should().Be(BabyMonitorCommitOutcome.Committed);

        _ = db.DidNotReceive().StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_refused_set_is_lost_whatever_the_state_now_holds()
    {
        var (redis, db, transaction, written) = Substitutes(setApplied: false);
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(true);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(_ => written());

        (await Commit(redis, TimeProvider.System)).Should().Be(BabyMonitorCommitOutcome.Lost);
    }

    [Fact]
    public async Task A_server_error_on_the_transaction_propagates_without_a_readback()
    {
        var (redis, db, transaction, _) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns<Task<bool>>(_ => throw new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "EXECABORT"));

        var commit = () => Commit(redis, TimeProvider.System);

        await commit.Should().ThrowAsync<RedisServerException>();
        _ = db.DidNotReceive().StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task An_aborted_transaction_throws_instead_of_reporting_an_outcome()
    {
        var (redis, db, transaction, _) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(false);

        var commit = () => Commit(redis, TimeProvider.System);

        await commit.Should().ThrowAsync<InvalidOperationException>();
        _ = db.DidNotReceive().StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task Idle_delete_of_a_profile_without_state_opens_no_transaction_when_there_is_no_stream()
    {
        var (redis, db, _, _) = Substitutes();
        db.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(false);

        (await new RedisBabyMonitorStateStore(redis, TimeProvider.System).TryDeleteIdleAsync(Guid.NewGuid(), null, CancellationToken.None)).Should().BeFalse();

        db.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IDatabase.CreateTransaction));
    }

    [Fact]
    public async Task Mark_alive_after_stop_sends_nothing_to_redis()
    {
        var (redis, db, _, _) = Substitutes();
        using var stop = new CancellationTokenSource(); stop.Cancel();

        var mark = () => new RedisBabyMonitorStateStore(redis, TimeProvider.System).MarkAliveAsync(DateTimeOffset.UnixEpoch, stop.Token);

        await mark.Should().ThrowAsync<OperationCanceledException>();
        db.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync));
    }

    private static (IConnectionMultiplexer Redis, IDatabase Db, ITransaction Transaction, Func<RedisValue> Written) Substitutes(bool setApplied = true)
    {
        var redis = Substitute.For<IConnectionMultiplexer>(); var db = Substitute.For<IDatabase>(); var transaction = Substitute.For<ITransaction>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.CreateTransaction(Arg.Any<object?>()).Returns(transaction);
        RedisValue written = RedisValue.Null;
        transaction.StringSetAsync(Arg.Any<RedisKey>(), Arg.Do<RedisValue>(value => written = value), Arg.Any<Expiration>(), Arg.Any<ValueCondition>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(setApplied));
        return (redis, db, transaction, () => written);
    }

    private static Task<BabyMonitorCommitOutcome> Commit(IConnectionMultiplexer redis, TimeProvider time)
        => new RedisBabyMonitorStateStore(redis, time).TryCommitAsync(Guid.NewGuid(), null,
            new BabyMonitorStoredState(1, new BabyMonitorMachineState(1, null, [], null, null, false, null), "0-0", [], Guid.NewGuid()), TimeSpan.FromMinutes(5), [], CancellationToken.None);

    private static async Task<BabyMonitorCommitOutcome> CommitAfterAmbiguousExecAsync(Exception failure, bool readbackMatches)
    {
        var (redis, db, transaction, written) = Substitutes();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns<Task<bool>>(_ => throw failure);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(_ => readbackMatches ? written() : "other-state");

        return await Commit(redis, TimeProvider.System);
    }
}
