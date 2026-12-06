using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Tests.Cluster.Units;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class RedisStartupValidatorTests
{
    private static RedisStartupValidator Build(IConnectionMultiplexer redis, int waitSeconds = 0, TimeProvider? time = null) =>
        new(redis, Options.Create(new RedisOptions { StartupWaitSeconds = waitSeconds }),
            NullLogger<RedisStartupValidator>.Instance, time ?? TimeProvider.System);

    private static (IConnectionMultiplexer Redis, IDatabase Db) AnswersAfter(int failures)
    {
        var calls = 0;
        var db = Substitute.For<IDatabase>();
        db.PingAsync(Arg.Any<CommandFlags>()).Returns(_ => Interlocked.Increment(ref calls) <= failures
            ? Task.FromException<TimeSpan>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "fake: still starting", null, CommandStatus.Unknown))
            : Task.FromResult(TimeSpan.FromMilliseconds(1)));
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        return (redis, db);
    }

    private static (IConnectionMultiplexer Redis, IDatabase Db) Reachable()
    {
        var db = Substitute.For<IDatabase>();
        db.PingAsync(Arg.Any<CommandFlags>()).Returns(TimeSpan.FromMilliseconds(1));
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        return (redis, db);
    }

    private static IConnectionMultiplexer Unreachable()
    {
        var db = Substitute.For<IDatabase>();
        db.PingAsync(Arg.Any<CommandFlags>())
            .Returns<Task<TimeSpan>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "fake: unreachable", null, CommandStatus.Unknown));
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        return redis;
    }

    [Fact]
    public async Task A_reachable_redis_lets_the_host_start_after_one_ping()
    {
        var (redis, db) = Reachable();

        var act = () => Build(redis).StartingAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        await db.Received(1).PingAsync(Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task An_unreachable_redis_refuses_start_on_a_single_replica()
    {
        var act = () => Build(Unreachable()).StartingAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>(
                "a single replica keeps its sessions and sign-in challenges in Redis too"))
            .Which.Message.Should().Contain("Redis:ConnectionString");
    }

    [Theory]
    [InlineData("8.2.3", true)]
    [InlineData("8.4.0", false)]
    [InlineData("8.10.3", false)]
    public async Task A_redis_without_native_compare_and_set_refuses_start(string version, bool refused)
    {
        var (redis, _) = Reachable();
        var server = Substitute.For<IServer>();
        server.IsConnected.Returns(true);
        server.Version.Returns(Version.Parse(version));
        redis.GetServers().Returns([server]);

        var act = () => Build(redis).StartingAsync(CancellationToken.None);

        if (refused)
        {
            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(version);
        }
        else
        {
            await act.Should().NotThrowAsync();
        }
    }

    [Fact]
    public async Task An_old_server_that_is_not_connected_does_not_refuse_start()
    {
        var (redis, _) = Reachable();
        var current = Substitute.For<IServer>();
        current.IsConnected.Returns(true);
        current.Version.Returns(new Version(8, 10, 3));
        var stale = Substitute.For<IServer>();
        stale.IsConnected.Returns(false);
        stale.Version.Returns(new Version(7, 0));
        redis.GetServers().Returns([current, stale]);

        var act = () => Build(redis).StartingAsync(CancellationToken.None);

        await act.Should().NotThrowAsync("only a server the backend talks to has to support native compare-and-set");
    }

    [Fact]
    public async Task A_redis_that_answers_within_the_wait_lets_the_host_start()
    {
        var time = new CountingTime();
        var (redis, db) = AnswersAfter(failures: 3);

        var start = Build(redis, waitSeconds: 60, time).StartingAsync(CancellationToken.None);
        for (var delay = 1; delay <= 3; delay++)
        {
            await CountingTime.UntilAsync(() => time.Timers == delay, $"retry delay {delay} is registered");
            time.Advance(RedisStartupValidator.RetryDelay);
        }

        await start.WaitAsync(TimeSpan.FromSeconds(30));
        await db.Received(4).PingAsync(Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task A_redis_that_never_answers_fails_start_once_the_wait_is_over()
    {
        var time = new CountingTime();
        var redis = Unreachable();

        var start = Build(redis, waitSeconds: 10, time).StartingAsync(CancellationToken.None);
        for (var advanced = 0; !start.IsCompleted && advanced < 100;)
        {
            var passed = advanced;
            await CountingTime.UntilAsync(() => start.IsCompleted || time.Timers > passed, "the next retry is registered");
            if (start.IsCompleted) break;
            time.Advance(RedisStartupValidator.RetryDelay);
            advanced++;
        }

        (await FluentActions.Awaiting(() => start).Should().ThrowAsync<InvalidOperationException>())
            .WithInnerException<RedisConnectionException>();
        time.Timers.Should().Be(5, "PINGs at 0, 2, 4, 6 and 8 s are retried and the one at 10 s ends the wait");
    }

    [Fact]
    public async Task Stopping_the_host_cancels_the_wait()
    {
        var time = new CountingTime();
        using var stopping = new CancellationTokenSource();

        var start = Build(Unreachable(), waitSeconds: 60, time).StartingAsync(stopping.Token);
        await CountingTime.UntilAsync(() => time.Timers == 1, "the first retry delay is registered");
        await stopping.CancelAsync();

        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_refusal_carries_the_redis_failure_as_its_cause()
    {
        var act = () => Build(Unreachable()).StartingAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithInnerException<RedisConnectionException>();
    }
}
